using System.Collections.Concurrent;
using DeskBox.Models;
using DeskBox.Services;

namespace DeskBox.Tests;

/// <summary>
/// Delay contracts for desktop auto-organization: a newly observed file is
/// held for the configured interval (the realtime preset is 10 seconds)
/// before the move runs, and a later change re-arms the wait from that
/// change instead of letting the file move on the original schedule.
/// </summary>
public sealed class DesktopAutoOrganizationWatcherDelayTests : IDisposable
{
    private readonly string _root =
        Path.Combine(Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task RealtimeDefault_HoldsANewFileForTenSecondsThenMovesIt()
    {
        using var harness = WatcherHarness.Create(_root, delaySeconds: 10);
        string desktopFile = Path.Combine(harness.DesktopPath, "note.txt");
        ArriveOnDesktop(desktopFile, "content");

        await WaitUntilAsync(
            () => harness.Clock.HasPendingDelay(TimeSpan.FromSeconds(10)));
        harness.Clock.Advance(TimeSpan.FromSeconds(9));
        Assert.True(File.Exists(desktopFile));

        // Cross the configured interval, then drive each stability probe.
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        await WaitUntilFileMovedAsync(harness, desktopFile);
        Assert.True(File.Exists(Path.Combine(harness.TargetStoragePath, "note.txt")));
        Assert.Equal("note.txt", Assert.Single(harness.Completed).FileName);
    }

    [Theory]
    [InlineData(300)]
    [InlineData(43200)]
    public async Task LongerPresets_HoldTheFileUntilTheConfiguredIntervalElapses(
        int delaySeconds)
    {
        using var harness = WatcherHarness.Create(_root, delaySeconds);
        string desktopFile = Path.Combine(harness.DesktopPath, "note.txt");
        ArriveOnDesktop(desktopFile, "content");

        var interval = TimeSpan.FromSeconds(delaySeconds);
        await WaitUntilAsync(() => harness.Clock.HasPendingDelay(interval));
        harness.Clock.Advance(interval - TimeSpan.FromSeconds(1));
        await WaitUntilAsync(() => harness.Clock.HasPendingDelay(TimeSpan.FromSeconds(1)));
        Assert.True(File.Exists(desktopFile));

        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilFileMovedAsync(harness, desktopFile);
        Assert.True(File.Exists(Path.Combine(harness.TargetStoragePath, "note.txt")));
    }

    [Fact]
    public async Task ChangeDuringTheWait_ReArmsItFromTheNewChange()
    {
        using var harness = WatcherHarness.Create(_root, delaySeconds: 60);
        string desktopFile = Path.Combine(harness.DesktopPath, "note.txt");
        ArriveOnDesktop(desktopFile, "v1");

        var interval = TimeSpan.FromSeconds(60);
        await WaitUntilAsync(() => harness.Clock.HasPendingDelay(interval));

        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        File.WriteAllText(desktopFile, "v2");
        // A Created event can have its own Changed follow-up at T0. At
        // T+30 only a newly armed timer has the full interval remaining.
        await WaitUntilAsync(() => harness.Clock.HasPendingDelay(interval));

        // Past the original due time: the re-armed wait must still hold.
        harness.Clock.Advance(TimeSpan.FromSeconds(31));
        await WaitUntilAsync(() => harness.Clock.HasPendingDelay(TimeSpan.FromSeconds(29)));
        Assert.True(File.Exists(desktopFile));

        harness.Clock.Advance(TimeSpan.FromSeconds(40));
        await WaitUntilFileMovedAsync(harness, desktopFile);
        Assert.Equal("v2", File.ReadAllText(Path.Combine(harness.TargetStoragePath, "note.txt")));
    }

    [Fact]
    public async Task DesktopInlineRenameActive_DefersNewZeroByteFileUntilRenameFinishes()
    {
        int renameActiveFlag = 1;
        int renameChecks = 0;
        using var harness = WatcherHarness.Create(
            _root,
            delaySeconds: 10,
            isDesktopRenameActive: () =>
            {
                bool active = Volatile.Read(ref renameActiveFlag) != 0;
                Interlocked.Increment(ref renameChecks);
                return active;
            });

        Assert.False(
            DeskBox.Platform.DesktopIconPositionInterop.IsRealDesktopInlineRenameActive(harness.DesktopPath));

        // Simulates Windows Explorer "Right-click -> New -> Text Document" (0-byte file while inline Edit is open).
        string desktopFile = Path.Combine(harness.DesktopPath, "新建 文本文档.txt");
        File.WriteAllBytes(desktopFile, []);

        await WaitUntilAsync(
            () => harness.Clock.HasPendingDelay(TimeSpan.FromSeconds(10)));
        harness.Clock.Advance(TimeSpan.FromSeconds(45));
        await AdvanceUntilAsync(harness.Clock, () => Volatile.Read(ref renameChecks) > 0);

        // Must remain untouched on the desktop while Explorer's inline rename is active.
        Assert.True(File.Exists(desktopFile));
        Assert.False(File.Exists(Path.Combine(harness.TargetStoragePath, "新建 文本文档.txt")));

        // Once inline rename finishes (Esc / focus commit), the deferred retry moves the file cleanly.
        Volatile.Write(ref renameActiveFlag, 0);
        harness.Clock.Advance(TimeSpan.FromSeconds(30));
        await WaitUntilFileMovedAsync(harness, desktopFile);
        Assert.True(File.Exists(Path.Combine(harness.TargetStoragePath, "新建 文本文档.txt")));
        Assert.Equal("新建 文本文档.txt", Assert.Single(harness.Completed).FileName);
    }

    // Write outside the watched folder first. A Create plus trailing
    // Changed from a single initial write would otherwise race the fake
    // clock jump, especially for the twelve-hour preset.
    private void ArriveOnDesktop(string desktopFile, string content)
    {
        string staging = Path.Combine(_root, "incoming.txt");
        File.WriteAllText(staging, content);
        File.Move(staging, desktopFile);
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static async Task WaitUntilFileMovedAsync(
        WatcherHarness harness,
        string desktopFile)
    {
        await AdvanceUntilAsync(harness.Clock, () => !File.Exists(desktopFile));
        // Moving precedes the persistent history, settings and completion
        // event. Keep this fixture alive until the transaction has finished.
        await WaitUntilAsync(() => !harness.Completed.IsEmpty);
    }

    // Advance only to registered timers. The serial stability probes each
    // register their own delay from an asynchronous continuation, which can
    // run later than several arbitrary wall-clock polling intervals.
    private static async Task AdvanceUntilAsync(ManualClock clock, Func<bool> condition)
    {
        DateTimeOffset end = clock.Now.AddMinutes(6);
        await WaitUntilAsync(() =>
        {
            if (condition())
            {
                return true;
            }

            clock.AdvanceToNextWait(end);
            return false;
        });
    }

    private static async Task WaitUntilAsync(
        Func<bool> condition,
        TimeSpan? timeout = null)
    {
        timeout ??= TimeSpan.FromSeconds(20);
        DateTime deadline = DateTime.UtcNow + timeout.Value;
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(condition(), "Condition was not met before the timeout.");
    }

    private sealed class WatcherHarness : IDisposable
    {
        public string DesktopPath { get; }
        public string TargetStoragePath { get; }
        public ManualClock Clock { get; }
        public ConcurrentQueue<DesktopAutoOrganizationCompleted> Completed { get; }

        private readonly DesktopAutoOrganizationWatcher _watcher;

        private WatcherHarness(
            string desktopPath,
            string targetStoragePath,
            DesktopAutoOrganizationWatcher watcher,
            ManualClock clock,
            ConcurrentQueue<DesktopAutoOrganizationCompleted> completed)
        {
            DesktopPath = desktopPath;
            TargetStoragePath = targetStoragePath;
            _watcher = watcher;
            Clock = clock;
            Completed = completed;
        }

        public static WatcherHarness Create(
            string root,
            int delaySeconds,
            Func<bool>? isDesktopRenameActive = null)
        {
            string desktopPath = Directory.CreateDirectory(
                Path.Combine(root, "desktop")).FullName;
            string targetStorage = Directory.CreateDirectory(
                Path.Combine(root, "docs-widget")).FullName;
            var settingsService = new SettingsService(Path.Combine(root, "settings"));
            settingsService.Settings.DesktopAutoOrganizationEnabled = true;
            settingsService.Settings.DesktopOrganization.DesktopAutoOrganizationDelaySeconds =
                delaySeconds;
            var widget = new WidgetConfig
            {
                Id = "docs-widget",
                Name = "Docs",
                WidgetKind = WidgetKind.File,
                MappedFolderPath = targetStorage
            };
            settingsService.Settings.Widgets.Add(widget);
            settingsService.Settings.DesktopOrganizationRules.Add(
                new DesktopOrganizationRule
                {
                    TargetWidgetId = widget.Id,
                    IsEnabled = true,
                    Extensions = [".txt"]
                });

            var clock = new ManualClock(
                new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero));
            var completed = new ConcurrentQueue<DesktopAutoOrganizationCompleted>();
            var fileService = new FileService();
            var organizer = TestOrganizerServices.Create(settingsService, fileService);
            var widgetManager = new WidgetManager(
                settingsService,
                fileService,
                organizer,
                new ThemeService(settingsService),
                new QuickCaptureService(
                    new QuickCaptureStore(Path.Combine(root, "quick-capture"))),
                () => desktopPath,
                recycleManagedFolderDeletes: false);
            var watcher = new DesktopAutoOrganizationWatcher(
                settingsService,
                organizer,
                widgetManager,
                () => desktopPath,
                () => clock.Now,
                clock.WaitAsync,
                isDesktopRenameActive);
            watcher.ItemOrganized += completed.Enqueue;
            watcher.Start();

            return new WatcherHarness(
                desktopPath,
                targetStorage,
                watcher,
                clock,
                completed);
        }

        public void Dispose() => _watcher.Dispose();
    }

    private sealed class ManualClock
    {
        private readonly object _gate = new();
        private readonly List<(DateTimeOffset DueTime, TaskCompletionSource<bool> Tcs)> _waiters = [];
        private DateTimeOffset _now;

        public ManualClock(DateTimeOffset start)
        {
            _now = start;
        }

        public DateTimeOffset Now
        {
            get
            {
                lock (_gate)
                {
                    return _now;
                }
            }
        }

        public Task WaitAsync(TimeSpan delay, CancellationToken cancellationToken)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            if (delay <= TimeSpan.Zero)
            {
                return Task.CompletedTask;
            }

            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate)
            {
                DateTimeOffset due = _now + delay;
                if (_now >= due)
                {
                    return Task.CompletedTask;
                }

                _waiters.Add((due, tcs));
            }

            CancellationTokenRegistration reg = cancellationToken.Register(() => tcs.TrySetCanceled(cancellationToken));
            _ = tcs.Task.ContinueWith(static (_, state) => ((CancellationTokenRegistration)state!).Dispose(), reg,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return tcs.Task;
        }

        public bool HasPendingDelay(TimeSpan remaining)
        {
            lock (_gate)
            {
                return _waiters.Any(w => !w.Tcs.Task.IsCompleted && w.DueTime - _now >= remaining);
            }
        }

        public void AdvanceToNextWait(DateTimeOffset limit)
        {
            TimeSpan step;
            lock (_gate)
            {
                DateTimeOffset? next = _waiters
                    .Where(w => !w.Tcs.Task.IsCompleted && w.DueTime <= limit)
                    .Min(w => (DateTimeOffset?)w.DueTime);
                if (next is null)
                {
                    return;
                }
                step = next.Value - _now;
            }
            Advance(step);
        }

        public void Advance(TimeSpan span)
        {
            List<TaskCompletionSource<bool>>? ready = null;
            lock (_gate)
            {
                _now += span;
                for (int i = _waiters.Count - 1; i >= 0; i--)
                {
                    if (_waiters[i].DueTime <= _now || _waiters[i].Tcs.Task.IsCompleted)
                    {
                        if (!_waiters[i].Tcs.Task.IsCompleted)
                        {
                            ready ??= [];
                            ready.Add(_waiters[i].Tcs);
                        }
                        _waiters.RemoveAt(i);
                    }
                }
            }

            if (ready is not null)
            {
                foreach (TaskCompletionSource<bool> tcs in ready)
                {
                    tcs.TrySetResult(true);
                }
            }
        }
    }
}
