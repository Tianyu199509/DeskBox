using System.Collections.Concurrent;
using System.Diagnostics;
using DeskBox.Services;
using Xunit;

namespace DeskBox.Tests;

/// <summary>
/// Regression tests for CW-2 C-08: every gate-holding await in <see cref="CustomWidgetDataStore"/>
/// must release the gate without needing the starting SynchronizationContext. Before the fix a
/// save started on the UI thread kept the gate while its continuation was posted back to the UI
/// thread; a synchronous read (ReadLogicJsOrNull / ReadLocaleCatalog) issued on that same UI
/// thread in the meantime blocked the thread the continuation needed, hanging the UI forever.
/// </summary>
/// <remarks>
/// The scenario is only exercised when the store I/O really yields to the caller. The probe
/// retries with fresh payloads until one operation yields; a cached synchronous write would
/// otherwise make the test pass without probing anything.
/// </remarks>
public sealed class CustomWidgetDataStoreGateContextTests : IDisposable
{
    private readonly string _tempRoot;

    public CustomWidgetDataStoreGateContextTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "DeskBox.Tests", "cw2-store-gate", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    [Fact]
    public async Task SaveAsync_HeldGate_IsReleasedWithoutTheBlockedCallerContext()
    {
        var store = new CustomWidgetDataStore("w-gate-save", Path.Combine(_tempRoot, "widgets"));
        int attempt = 0;
        Task StartSave()
        {
            attempt++;
            return store.SaveAsync(new CustomWidgetStorePayload
            {
                Settings = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["bulk"] = new string((char)('a' + (attempt % 26)), 256 * 1024),
                    ["attempt"] = attempt.ToString(System.Globalization.CultureInfo.InvariantCulture)
                }
            });
        }

        GateProbeResult result = await GateProbe.RunAsync(StartSave, () => store.ReadLogicJsOrNull());

        Assert.True(result.FinishedWithoutPump, result.Describe("ReadLogicJsOrNull"));
        Assert.Null(result.Failure);
        Assert.True(File.Exists(store.StorePath));
        AssertProbedGateIsReleasedQuickly(result);
    }

    [Fact]
    public async Task LoadAsync_HeldGate_IsReleasedWithoutTheBlockedCallerContext()
    {
        var store = new CustomWidgetDataStore("w-gate-load", Path.Combine(_tempRoot, "widgets"));
        await store.SaveAsync(new CustomWidgetStorePayload
        {
            Settings = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["bulk"] = new string('z', 256 * 1024)
            }
        });
        string expectedHash = store.LastSavedStoreContentHash;

        Task<CustomWidgetStorePayload> StartLoad()
        {
            // Drop the in-memory cache so the next load has to read from disk inside the gate.
            CustomWidgetDataStore.TrimInMemoryPayloads();
            return store.LoadAsync();
        }

        GateProbeResult result = await GateProbe.RunAsync(StartLoad, () => store.ReadLocaleCatalog());

        Assert.True(result.FinishedWithoutPump, result.Describe("ReadLocaleCatalog"));
        Assert.Null(result.Failure);
        Assert.Equal(expectedHash, store.LastSavedStoreContentHash);
        AssertProbedGateIsReleasedQuickly(result);
    }

    private static void AssertProbedGateIsReleasedQuickly(GateProbeResult result)
    {
        if (!result.ProbedYieldingOperation)
        {
            return;
        }

        Assert.True(result.SyncReadElapsed < TimeSpan.FromSeconds(10),
            $"Synchronous read took {result.SyncReadElapsed.TotalMilliseconds:F0} ms while the gate was held " +
            "by an in-flight asynchronous operation.");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    private readonly record struct GateProbeResult(
        bool FinishedWithoutPump,
        bool ProbedYieldingOperation,
        TimeSpan SyncReadElapsed,
        Exception? Failure)
    {
        public string Describe(string syncReadName) => FinishedWithoutPump
            ? string.Empty
            : $"{syncReadName}() stayed blocked while the gate was held by an in-flight asynchronous " +
              "operation: the gate release was waiting for the blocked caller context (sync-over-async deadlock).";
    }

    /// <summary>
    /// Runs <paramref name="startGateHoldingOperation"/> on a thread whose SynchronizationContext
    /// queues continuations instead of running them (a busy UI thread), then calls
    /// <paramref name="synchronousRead"/> on that same thread. The synchronous read must return
    /// without the queued continuations ever being pumped.
    /// </summary>
    private static class GateProbe
    {
        private const int MaxAttempts = 25;

        public static async Task<GateProbeResult> RunAsync(Func<Task> startGateHoldingOperation, Action synchronousRead)
        {
            var context = new QueuingSynchronizationContext();
            // Deliberately not disposed: on a real regression the probe thread can outlive this
            // method, and Set() on a disposed handle would crash the test host.
            var completed = new ManualResetEventSlim(false);
            var result = new GateProbeResult(false, false, Timeout.InfiniteTimeSpan, null);

            var probeThread = new Thread(() =>
            {
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    for (int attempt = 0; attempt < MaxAttempts; attempt++)
                    {
                        Task operation = startGateHoldingOperation();
                        if (operation.IsCompleted)
                        {
                            // Completed synchronously: nothing was probed, try a fresh operation.
                            operation.GetAwaiter().GetResult();
                            continue;
                        }

                        Stopwatch stopwatch = Stopwatch.StartNew();
                        synchronousRead();
                        stopwatch.Stop();

                        while (!operation.IsCompleted)
                        {
                            // Only reached once the gate was released without this context.
                            context.PumpAll();
                            Thread.Sleep(10);
                        }

                        operation.GetAwaiter().GetResult();
                        result = new GateProbeResult(true, true, stopwatch.Elapsed, null);
                        break;
                    }

                    result = result with { FinishedWithoutPump = true };
                }
                catch (Exception ex)
                {
                    result = result with { Failure = ex };
                }
                finally
                {
                    try
                    {
                        completed.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            });
            probeThread.IsBackground = true;
            probeThread.Start();

            bool finishedInTime = await Task.Run(() => completed.Wait(TimeSpan.FromSeconds(30)));
            if (!finishedInTime)
            {
                // Watchdog: run the continuations the probe thread is waiting on so a regression
                // fails the test instead of hanging the test host.
                context.PumpAll();
                await Task.Run(() => completed.Wait(TimeSpan.FromSeconds(30)));
            }

            return result with { FinishedWithoutPump = finishedInTime && result.Failure is null };
        }
    }

    /// <summary>
    /// Mimics a UI thread that is busy: continuations are queued and only run when pumped.
    /// </summary>
    private sealed class QueuingSynchronizationContext : SynchronizationContext
    {
        private readonly BlockingCollection<(SendOrPostCallback Callback, object? State)> _queue = new();

        public override void Post(SendOrPostCallback d, object? state) => _queue.Add((d, state));

        public override void Send(SendOrPostCallback d, object? state) => d(state);

        public void PumpAll()
        {
            while (_queue.TryTake(out (SendOrPostCallback Callback, object? State) item, 0))
            {
                item.Callback(item.State);
            }
        }
    }
}
