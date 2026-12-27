using DeskBox.Controls;
using DeskBox.Helpers;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Media;
using DeskBox.ViewModels;
using Microsoft.UI.Xaml;
using Windows.UI;

namespace DeskBox.Tests;

public sealed class MusicPlaybackSyncRegressionTests
{
    [Fact]
    public async Task PinWaitsForPlayerAndRebindsWithoutControllingTheBrowser()
    {
        var player = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Playing, ThumbnailBytes = [7, 8],
            SourceApp = "Spotify.exe", SessionId = "spotify-0"
        };
        using var vm = CreateReadyMusicViewModel(player);
        Assert.True(await vm.SelectSessionAsync(player.SessionId));
        Assert.Equal("Spotify.exe", vm.PinnedApp);
        player.SourceApp = "chrome.exe";
        player.SessionId = "browser";
        player.Title = "Browser video";
        await vm.RefreshAsync();
        Assert.Null(vm.PreferredSessionId);
        Assert.False(vm.HasPlayableMedia);
        await vm.TogglePlayPauseAsync();
        Assert.Equal(0, player.PlayCallCount + player.PauseCallCount);
        player.SourceApp = "Spotify.exe";
        player.SessionId = "spotify-1";
        player.Title = "Back again";
        await vm.RefreshAsync();
        Assert.Equal("spotify-1", vm.PreferredSessionId);
        Assert.Equal("Back again", vm.Title);
        Assert.True(await vm.SelectSessionAsync((string?)null));
        Assert.True(vm.IsFollowingSystemSession);
        Assert.Empty(vm.PinnedApp);
        Assert.Null(vm.PreferredSessionId);
    }

    [Fact]
    public async Task SourceSwitch_DiscardsStaleVolumeReadAndQueuedWrites()
    {
        var player = new FakeMusicSessionController { SourceApp = "Spotify.exe", SessionId = "s", ThumbnailBytes = [1] };
        var volume = new FakeMusicVolumeController { ReadDelayMs = 150, HasSessionVolume = true };
        using var vm = CreateReadyMusicViewModel(player, volume);
        var stale = vm.RefreshVolumeAsync();
        player.SourceApp = "Tidal.exe";
        player.SessionId = "t";
        await vm.RefreshAsync();
        volume.ReadDelayMs = 0;
        Assert.True(await vm.RefreshVolumeAsync());
        Assert.False(await stale);
        Assert.True(vm.HasSessionVolume);
        var block = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        volume.Gate = block.Task;
        var write = vm.SetSessionVolumeAsync(0.4);
        await vm.SetSessionVolumeAsync(0.8);
        player.SourceApp = "Spotify.exe";
        player.SessionId = "s2";
        await vm.RefreshAsync();
        block.SetResult(true);
        await write;
        Assert.Equal(1, volume.SetSessionVolumeCallCount);
        Assert.Equal("Tidal.exe", volume.LastWriteApp);
        Assert.False(vm.HasSessionVolume);
        Assert.Equal(0, volume.SetSystemVolumeCallCount);
    }

    [Fact]
    public async Task PendingCoverRetry_DoesNotRefreshHiddenPlayerAndRecoversOnReveal()
    {
        var player = new FakeMusicSessionController { ThumbnailBytes = null };
        using var vm = CreateReadyMusicViewModel(player);
        int visibleReads = player.GetCurrentSessionInfoCallCount;
        Assert.True(visibleReads > 0);
        vm.OnWindowVisibilityChanged(false);
        player.Title = "Changed while hidden";
        player.ThumbnailBytes = [5, 7, 9];
        await Task.Delay(450);
        Assert.Equal(visibleReads, player.GetCurrentSessionInfoCallCount);

        vm.OnWindowVisibilityChanged(true);
        vm.OnWindowRevealCompleted();
        Assert.Equal(player.Title, vm.Title);
        Assert.True(vm.HasAppliedCoverForCurrentTrackForTesting);
    }

    [Fact]
    public async Task PlayingThroughTrackChange_NotifiesSpectrumOnlyForNewTrack()
    {
        var player = new FakeMusicSessionController { PlaybackState = MusicPlaybackState.Playing };
        using var vm = CreateReadyMusicViewModel(player);
        await vm.RefreshAsync();
        string? first = vm.TrackIdentity;
        int changes = 0;
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.TrackIdentity)) changes++;
        };
        player.Position += TimeSpan.FromSeconds(2);
        player.ThumbnailBytes = [1, 2, 3];
        await vm.RefreshAsync();
        Assert.Equal(0, changes);
        player.Title = "Another song";
        player.Artist = "Another artist";
        await vm.RefreshAsync();
        await vm.RefreshAsync();
        Assert.True(vm.IsPlaying);
        Assert.NotEqual(first, vm.TrackIdentity);
        Assert.Equal(1, changes);
    }

    [Fact]
    public async Task EmptyPlayingSession_DisablesSpectrumAndClockAndRecoversWithoutPlaybackStateChange()
    {
        var player = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Playing, Title = "track", Artist = "",
            Position = TimeSpan.Zero, Duration = TimeSpan.Zero
        };
        using var vm = CreateReadyMusicViewModel(player);
        await vm.RefreshAsync();
        Assert.True(vm.HasPlayableMedia);
        Assert.True(vm.ShouldAdvancePlaybackClock);
        player.Title = "";
        await vm.RefreshAsync();
        Assert.False(vm.HasPlayableMedia);
        Assert.False(vm.ShouldAdvancePlaybackClock);
        Assert.Equal(TimeSpan.Zero, vm.Position);
        Assert.Equal("--:--", vm.PositionText);

        player.Title = "next track";
        await vm.RefreshAsync();
        Assert.True(vm.HasPlayableMedia);
        Assert.True(vm.ShouldAdvancePlaybackClock);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeviceMediaSubscription_UpdatesOnExternalSkipAndReleasesWhenHidden(bool includeMusicSource)
    {
        var directory = Directory.CreateTempSubdirectory("deskbox-device-media-");
        try
        {
            const string id = "custom.media-events";
            var settings = new SettingsService(Path.Combine(directory.FullName, "settings"));
            var store = new CustomWidgetDataStore(id, Path.Combine(directory.FullName, "widgets"));
            string musicSource = includeMusicSource ? """, {"type":"music"}""" : string.Empty;
            await store.WriteWorkspaceBundleAsync($$$"""
                {
                  "schemaVersion": 1, "id":"custom.media-events", "name":"Media events",
                  "sources":[{"type":"deviceState","intervalMs":60000}{{{musicSource}}}],
                  "root":"label","elements":{"label":{"type":"Text","text":"${$device.mediaTitle}"}}
                }
                """, logicJs: null, locales: null);
            var trust = new CustomWidgetTrustStore(Path.Combine(directory.FullName, "trust"));
            trust.SetPermissionOverride(id, CustomWidgetPermissionKind.SystemAndClipboard, true);
            var player = new FakeMusicSessionController { ThumbnailBytes = [1] };
            var source = new CustomWidgetMusicSource(() => player, () => directory.FullName);
            using var widget = new CustomWidgetViewModel(
                new WidgetConfig { Id = id, Name = "Media events", WidgetKind = WidgetKind.Custom },
                new LocalizationService(settings), store, systemControlService: new(settings) { MusicSource = source },
                settingsService: settings) { TrustStoreOverride = trust };
            await widget.InitializeAsync();
            await WaitUntilAsync(() => widget.CreateEvaluationContext().DeviceState.MediaTitle == player.Title, 3000);
            player.Title = "Next track";
            player.ThumbnailBytes = [2];
            player.RaiseMediaPropertiesChanged();
            await WaitUntilAsync(() =>
            {
                var ctx = widget.CreateEvaluationContext();
                return ctx.DeviceState.MediaTitle == "Next track" &&
                    (!includeMusicSource || (ctx.Music.Title == "Next track" && ctx.Music.CoverPath == ctx.DeviceState.MediaCoverPath));
            }, 3000);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(widget.CreateEvaluationContext().DeviceState.MediaCoverPath));
            if (includeMusicSource)
            {
                trust.SetPermissionOverride(id, CustomWidgetPermissionKind.SystemAndClipboard, false);
                widget.CapabilityHost.DeviceState.UpdateSubscription();
                Assert.Empty(widget.CreateEvaluationContext().DeviceState.MediaCoverPath);
                Assert.True(source.IsObserved); // The music source still owns its independent subscription.
                player.Title = "After revocation";
                player.RaiseMediaPropertiesChanged();
                await WaitUntilAsync(() => widget.CreateEvaluationContext().Music.Title == "After revocation", 3000);
                Assert.Empty(widget.CreateEvaluationContext().DeviceState.MediaTitle);
            }

            widget.OnWindowVisibilityChanged(false);
            await player.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(source.IsObserved);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task CustomWidgetObserver_HoldsKnownPlaceholderAndReloadsRestoredFile()
    {
        var dir = Directory.CreateTempSubdirectory();
        var clock = new ObserverClock();
        var fake = new FakeMusicSessionController { Title = "First", ThumbnailBytes = [1] };
        var observer = new CustomWidgetMusicObserver(fake, () => dir.FullName, null, clock);
        try
        {
            string icon = (await observer.ReadAsync()).CoverPath;
            fake.ThumbnailBytes = [2];
            var art = await observer.ReadAsync(forceRefresh: true);
            Assert.NotEqual(icon, art.CoverPath);
            fake.Title = "Second";
            fake.ThumbnailBytes = [1];
            var held = await observer.ReadAsync(forceRefresh: true);
            Assert.Equal("Second", held.Title);
            Assert.Equal(art.CoverPath, held.CoverPath);
            clock.ElapseWithoutTimer(1000);
            var fallback = await observer.ReadAsync(forceRefresh: true);
            Assert.Equal(icon, fallback.CoverPath);

            File.Delete(icon);
            var restored = await observer.ReadAsync(forceRefresh: true);
            Assert.Equal(icon, restored.CoverPath);
            Assert.True(restored.CoverRevision > fallback.CoverRevision);
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(icon));

            fake.ThumbnailBytes = null;
            fake.Title = "Without artwork";
            Assert.Empty((await observer.ReadAsync(forceRefresh: true)).CoverPath);
        }
        finally
        {
            observer.Dispose();
            await fake.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task CustomWidgetObserver_ProjectsProgressAndRecoversSilentPausedCoverAfterShortProbes()
    {
        var dir = Directory.CreateTempSubdirectory("deskbox-music-");
        var clock = new ObserverClock();
        var fake = new FakeMusicSessionController { ThumbnailBytes = [1], PlaybackState = MusicPlaybackState.Playing };
        fake.UtcNow = clock.GetUtcNow;
        var observer = new CustomWidgetMusicObserver(fake, () => dir.FullName, null, clock);
        try
        {
            var first = await observer.ReadAsync();
            for (int i = 0; i < 5; i++)
            {
                clock.ElapseWithoutTimer(1000);
                Assert.Equal(first.PositionSeconds + i + 1, (await observer.ReadAsync()).PositionSeconds);
            }
            Assert.Equal(1, fake.GetCurrentSessionInfoCallCount);
            fake.Title = "B";
            fake.PlaybackState = MusicPlaybackState.Paused;
            var transition = await observer.ReadAsync(forceRefresh: true);
            Assert.Equal(first.CoverPath, transition.CoverPath);
            // Drive each scheduled timer without a native event or a wall-clock delay.
            foreach (int delay in new[] { 300, 600, 1100, 2000 })
                await clock.FireAfterAsync(delay);
            fake.ThumbnailBytes = [2];
            await clock.FireAfterAsync(30_000);
            await WaitUntilAsync(() => fake.GetCurrentSessionInfoCallCount >= 7 &&
                Directory.GetFiles(dir.FullName, "smtc-cover-*.png").Length == 2, timeoutMs: 3000);
            await clock.WaitForScheduleAsync(30_000);
            var recovered = await observer.ReadAsync();
            Assert.Equal("B", recovered.Title);
            Assert.Equal(transition.PositionSeconds, recovered.PositionSeconds);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(recovered.CoverPath));
        }
        finally
        {
            observer.Dispose();
            await fake.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task CustomWidgetObserver_DiscardsInflightSnapshotAfterSessionChange()
    {
        var dir = Directory.CreateTempSubdirectory("deskbox-music-");
        var fake = new FakeMusicSessionController { ThumbnailBytes = [1] };
        var seen = new System.Collections.Concurrent.ConcurrentQueue<Task<CustomWidgetMusicSnapshot>>();
        var observer = new CustomWidgetMusicObserver(fake, () => dir.FullName,
            source => seen.Enqueue(source.ReadAsync()));
        try
        {
            await observer.ReadAsync();
            fake.Title = "obsolete";
            fake.ThumbnailBytes = [2];
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            fake.DelayNextInfo = async () => { entered.SetResult(); await release.Task; };
            var pending = observer.ReadAsync(forceRefresh: true);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            fake.SessionId = "other-player";
            fake.Title = "current";
            fake.ThumbnailBytes = [3];
            fake.RaiseCurrentSessionChanged();
            release.SetResult();
            var snapshot = await pending.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal("current", snapshot.Title);
            Assert.Equal(new byte[] { 3 }, File.ReadAllBytes(snapshot.CoverPath));
            Assert.DoesNotContain(await Task.WhenAll(seen), snapshot => snapshot.Title == "obsolete");
        }
        finally
        {
            observer.Dispose();
            await fake.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task MetadataDueDuringFailedInitializationObservesCooldownAndRecovers()
    {
        var dir = Directory.CreateTempSubdirectory();
        var clock = new ObserverClock();
        var player = new FakeMusicSessionController();
        var observer = new CustomWidgetMusicObserver(player, () => dir.FullName, null, clock);
        try
        {
            var original = await observer.ReadAsync().WaitAsync(TimeSpan.FromSeconds(3));
            await clock.WaitForScheduleAsync(300);
            int failures = 0;
            player.OnInitialize = () =>
            {
                Interlocked.Increment(ref failures);
                clock.ElapseWithoutTimer(200);
                throw new InvalidOperationException("Session unavailable");
            };
            player.RaiseMediaPropertiesChanged();
            await clock.WaitForScheduleAsync(30_000);
            for (int i = 0; i < 12; i++)
                player.RaiseMediaPropertiesChanged();
            Assert.Equal(original.Title,
                (await observer.ReadAsync(forceRefresh: true).WaitAsync(TimeSpan.FromSeconds(2))).Title);
            Assert.Equal(1, Volatile.Read(ref failures));

            player.OnInitialize = null;
            player.Title = "Recovered";
            await clock.FireAfterAsync(30_000);
            await clock.WaitForScheduleAsync(300);
            Assert.Equal("Recovered", (await observer.ReadAsync()).Title);
        }
        finally
        {
            observer.Dispose();
            await player.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            dir.Delete(true);
        }
    }

    // One-shot timer controlled by the test; Change publishes the absolute deadline.
    private sealed class ObserverClock : TimeProvider, ITimer
    {
        private long _now;
        private long _due = -1;
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private TimerCallback? _callback;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Interlocked.Read(ref _now);
        public override DateTimeOffset GetUtcNow() => _start.AddMilliseconds(GetTimestamp());
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            _callback = callback;
            return this;
        }
        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Interlocked.Exchange(ref _due, GetTimestamp() + (long)dueTime.TotalMilliseconds);
            return true;
        }
        public void ElapseWithoutTimer(int ms) => Interlocked.Add(ref _now, ms);
        public Task WaitForScheduleAsync(int delay) =>
            WaitUntilAsync(() => Interlocked.Read(ref _due) == GetTimestamp() + delay, timeoutMs: 3000);
        public async Task FireAfterAsync(int ms)
        {
            await WaitForScheduleAsync(ms);
            Interlocked.Exchange(ref _due, -1);
            ElapseWithoutTimer(ms);
            _callback!(null);
        }
        public void Dispose() { }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task CoverCachePrunesOnlyItsOwnPublishedArtwork()
    {
        var directory = Directory.CreateTempSubdirectory("deskbox-cover-prune-");
        try
        {
            string userFile = Path.Combine(directory.FullName, "smtc-cover-my-picture.png");
            await File.WriteAllTextAsync(userFile, "keep");
            var oldTime = DateTime.UtcNow.AddDays(-2);
            File.SetLastWriteTimeUtc(userFile, oldTime.AddDays(-1));
            for (int i = 0; i < 32; i++)
            {
                string cached = Path.Combine(directory.FullName, $"smtc-cover-{i:x16}.jpg");
                await File.WriteAllTextAsync(cached, "old");
                File.SetLastWriteTimeUtc(cached, oldTime.AddMinutes(i));
            }

            var cache = new CustomWidgetMusicCoverCache(() => directory.FullName);
            var player = new FakeMusicSessionController { ThumbnailBytes = [19, 20] };
            var info = await player.GetCurrentSessionInfoAsync();
            string fresh = await cache.ResolveAsync(info!);
            Assert.Equal(new byte[] { 19, 20 }, await File.ReadAllBytesAsync(fresh));
            Assert.False(File.Exists(Path.Combine(directory.FullName, "smtc-cover-0000000000000000.jpg")));
            Assert.Equal("keep", await File.ReadAllTextAsync(userFile));
            Assert.Equal(33, directory.GetFiles().Length);
        }
        finally { directory.Delete(true); }
    }

    [Fact]
    public async Task CustomWidgetCover_ChangesPathWhenLateBytesArriveAndReusesAlbumArtwork()
    {
        var directory = Directory.CreateTempSubdirectory("deskbox-smtc-");
        try
        {
            var cache = new CustomWidgetMusicCoverCache(() => directory.FullName);
            var player = new FakeMusicSessionController { ThumbnailBytes = [1], Title = "A" };
            async Task<string> ReadAsync()
            {
                var info = await player.GetCurrentSessionInfoAsync(knownCoverFingerprint: cache.KnownFingerprint);
                return await cache.ResolveAsync(info!);
            }
            string first = await ReadAsync();
            player.Title = "B";
            Assert.Equal(first, await ReadAsync());
            player.ThumbnailBytes = [2];
            string second = await ReadAsync();
            Assert.NotEqual(first, second);
            Assert.Equal(new byte[] { 2 }, File.ReadAllBytes(second));
            player.Title = "C";
            Assert.Equal(second, await ReadAsync());
            player.ThumbnailBytes = [1];
            Assert.Equal(first, await ReadAsync());
            File.Delete(first);
            Assert.Equal(first, await ReadAsync());
            Assert.Equal(new byte[] { 1 }, File.ReadAllBytes(first));
            player.Title = string.Empty;
            player.Artist = string.Empty;
            player.ThumbnailBytes = new byte[4 * 1024 * 1024];
            string large = await ReadAsync();
            Assert.Equal(4 * 1024 * 1024, new FileInfo(large).Length);
            player.ThumbnailBytes = new byte[8 * 1024 * 1024 + 1];
            Assert.Equal(string.Empty, await ReadAsync());
            player.ThumbnailBytes = null;
            Assert.Equal(string.Empty, await ReadAsync());
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task TogglePlayPauseAsync_UpdatesImmediatelyAndHoldsThroughDelayedSmtcTransition()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Paused,
            CanPlay = true,
            CanPause = true,
            UpdateStateImmediatelyOnCommand = false
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        Assert.False(viewModel.IsPlaying);
        Assert.Equal(Visibility.Visible, viewModel.PlayIconVisibility);
        Assert.Equal(Visibility.Collapsed, viewModel.PauseIconVisibility);

        Task toggleTask = viewModel.TogglePlayPauseAsync();

        // Audio started in player, SMTC still temporarily reports Paused / Changing (Unknown).
        Assert.Equal(1, fakeService.PlayCallCount);
        Assert.True(viewModel.IsPlaying);
        Assert.Equal(Visibility.Collapsed, viewModel.PlayIconVisibility);
        Assert.Equal(Visibility.Visible, viewModel.PauseIconVisibility);

        fakeService.PlaybackState = MusicPlaybackState.Unknown;
        fakeService.RaisePlaybackInfoChanged();
        Assert.True(viewModel.IsPlaying);

        await Task.Delay(320);
        Assert.True(viewModel.IsPlaying);

        // Player finishes fade-in and reports Playing.
        fakeService.PlaybackState = MusicPlaybackState.Playing;
        fakeService.RaisePlaybackInfoChanged();

        await toggleTask;
        Assert.True(viewModel.IsPlaying);
        Assert.Equal(MusicPlaybackState.Playing, viewModel.PlaybackState);
    }

    [Fact]
    public async Task TogglePlayPauseAsync_ReconcilesBackToPausedWhenPlayerRemainsPausedAfterSettleWindow()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Paused,
            CanPlay = true,
            CanPause = false,
            UpdateStateImmediatelyOnCommand = false
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        await viewModel.TogglePlayPauseAsync();

        Assert.Equal(1, fakeService.PlayCallCount);
        Assert.False(viewModel.IsPlaying);
        Assert.Equal(MusicPlaybackState.Paused, viewModel.PlaybackState);
    }

    [Fact]
    public async Task TogglePlayPauseAsync_WorksEvenBeforeWindowRevealCompletion()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Paused,
            CanPlay = true,
            CanPause = true,
            UpdateStateImmediatelyOnCommand = true
        };
        var config = new WidgetConfig
        {
            Id = "music-pre-reveal",
            WidgetKind = WidgetKind.Music,
            Name = "Music"
        };
        using var viewModel = new MusicWidgetViewModel(
            config,
            fakeService,
            TestServices.CreateLocalizationService());

        await viewModel.InitializeAsync();
        viewModel.OnWindowVisibilityChanged(true);
        // Intentionally do not call OnWindowRevealCompleted() yet (simulates 240ms reveal window).

        await viewModel.TogglePlayPauseAsync();

        Assert.Equal(1, fakeService.PlayCallCount);
        Assert.True(viewModel.IsPlaying);
        Assert.Equal(MusicPlaybackState.Playing, viewModel.PlaybackState);
    }

    [Fact]
    public async Task MonitorOcclusionSuspendAndResume_RestoresSmtcEventSynchronization()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Paused,
            CanPlay = true,
            CanPause = true
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        // Simulate monitor occlusion suspend (maximized foreground window on desktop).
        viewModel.OnWindowVisibilityChanged(false);

        // External player starts playing while widget is occluded.
        fakeService.PlaybackState = MusicPlaybackState.Playing;
        fakeService.RaisePlaybackInfoChanged();
        Assert.False(viewModel.IsPlaying);

        // Simulate un-occlusion resume (OnWindowVisibilityChanged(true) + OnWindowRevealCompleted()).
        viewModel.OnWindowVisibilityChanged(true);
        viewModel.OnWindowRevealCompleted();
        await Task.Delay(50);

        Assert.True(viewModel.IsPlaying);

        // Subsequent external player pause/play events continue syncing cleanly.
        fakeService.PlaybackState = MusicPlaybackState.Paused;
        fakeService.RaisePlaybackInfoChanged();
        await Task.Delay(20);
        Assert.False(viewModel.IsPlaying);
    }

    [Fact]
    public async Task TimelineChanged_SyncsConcretePlaybackStateWhenPlaybackInfoReportedChanging()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Unknown,
            CanPlay = true,
            CanPause = true
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();
        Assert.False(viewModel.IsPlaying);

        fakeService.PlaybackState = MusicPlaybackState.Playing;
        fakeService.Position = TimeSpan.FromSeconds(12);
        fakeService.RaiseTimelinePropertiesChanged();
        await Task.Delay(20);

        Assert.True(viewModel.IsPlaying);
        Assert.Equal(MusicPlaybackState.Playing, viewModel.PlaybackState);
    }

    [Fact]
    public void MonitorOcclusionSourceContract_RoutesThroughWindowSuspendAndResumeWithRevealCompletion()
    {
        string wmMemorySource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Services/WidgetManager.Memory.cs"));
        string windowInteractionSource = File.ReadAllText(
            TestPaths.FromRepository("src/DeskBox/Views/ContentWidgetWindow.WindowInteraction.cs"));

        Assert.Contains("window.SuspendContentForMonitorOcclusion();", wmMemorySource, StringComparison.Ordinal);
        Assert.Contains("window.ResumeContentFromMonitorOcclusion();", wmMemorySource, StringComparison.Ordinal);
        Assert.DoesNotContain("window.CurrentContent?.OnWindowVisibilityChanged(", wmMemorySource, StringComparison.Ordinal);

        int resumeStart = windowInteractionSource.IndexOf(
            "internal void ResumeContentFromMonitorOcclusion()",
            StringComparison.Ordinal);
        Assert.True(resumeStart >= 0);
        string resumeSlice = windowInteractionSource[resumeStart..];
        Assert.Contains("QueueVisibleContentResume();", resumeSlice, StringComparison.Ordinal);
        Assert.Contains("_contentHost.OnWindowRevealCompleted();", resumeSlice, StringComparison.Ordinal);
    }

    [Fact]
    public void SelectSystemSessionCandidateIndex_PrefersPlayingPlayerAndRetainsPausedCurrentSession()
    {
        // Browser tab is system-current & paused, while music player is actively playing -> pick playing player.
        int playingIndex = MusicSessionService.SelectSystemSessionCandidateIndex(
        [
            new SystemSessionCandidate(MusicPlaybackState.Paused, IsClosed: false, IsSystemCurrent: true, IsPreviousCurrent: false),
            new SystemSessionCandidate(MusicPlaybackState.Playing, IsClosed: false, IsSystemCurrent: false, IsPreviousCurrent: false)
        ]);
        Assert.Equal(1, playingIndex);

        // Music player paused and Windows cleared GetCurrentSession() -> retain previous current session instead of jumping to index 0.
        int retainedPausedIndex = MusicSessionService.SelectSystemSessionCandidateIndex(
        [
            new SystemSessionCandidate(MusicPlaybackState.Paused, IsClosed: false, IsSystemCurrent: false, IsPreviousCurrent: false),
            new SystemSessionCandidate(MusicPlaybackState.Paused, IsClosed: false, IsSystemCurrent: false, IsPreviousCurrent: true)
        ]);
        Assert.Equal(1, retainedPausedIndex);
    }

    [Fact]
    public async Task ChromiumBrowserSession_ReplacesInitialAppIconPlaceholderWithoutSecondMediaPropertiesEvent()
    {
        byte[] braveIconBytes = CreateSyntheticImagePayload(seed: 0x11, length: 1024);
        byte[] song1ArtworkBytes = CreateSyntheticImagePayload(seed: 0xA1, length: 4096);
        ulong braveIconFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(braveIconBytes);
        ulong song1ArtworkFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(song1ArtworkBytes);

        var fakeService = new FakeMusicSessionController
        {
            SessionId = MusicSessionService.CreateSessionId("brave.exe", 0),
            SourceApp = "brave.exe",
            Title = "Song One",
            Artist = "Artist One",
            Album = "Album One",
            PlaybackState = MusicPlaybackState.Playing,
            ThumbnailBytes = braveIconBytes
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        // Initially shows Brave's placeholder icon because Song 1's cover is still downloading.
        Assert.Equal(braveIconFp, viewModel.CurrentCoverFingerprintForTesting);
        Assert.Equal(1, viewModel.DecodedCoverApplyCountForTesting);

        // Chromium finishes fetching YouTube Music artwork and updates SMTC Thumbnail WITHOUT a second MediaPropertiesChanged.
        await Task.Delay(150);
        fakeService.ThumbnailBytes = song1ArtworkBytes;

        // Late cover probe detects the updated stream, applies real artwork, and learns Brave's app icon as the session placeholder.
        await WaitUntilAsync(() => viewModel.CurrentCoverFingerprintForTesting == song1ArtworkFp, timeoutMs: 2200);
        Assert.Equal(song1ArtworkFp, viewModel.CurrentCoverFingerprintForTesting);
        Assert.Equal(braveIconFp, viewModel.SessionPlaceholderFingerprintForTesting);
        Assert.Equal(2, viewModel.DecodedCoverApplyCountForTesting);
    }

    [Fact]
    public async Task ChromiumBrowserSession_SubsequentTrackSkipSuppressesAppIconFlashAndAppliesDownloadedCover()
    {
        byte[] braveIconBytes = CreateSyntheticImagePayload(seed: 0x22, length: 1024);
        byte[] song1ArtworkBytes = CreateSyntheticImagePayload(seed: 0xB1, length: 4096);
        byte[] song2ArtworkBytes = CreateSyntheticImagePayload(seed: 0xB2, length: 4096);
        ulong braveIconFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(braveIconBytes);
        ulong song1ArtworkFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(song1ArtworkBytes);
        ulong song2ArtworkFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(song2ArtworkBytes);

        var fakeService = new FakeMusicSessionController
        {
            SessionId = MusicSessionService.CreateSessionId("brave.exe", 0),
            SourceApp = "brave.exe",
            Title = "First Song",
            Artist = "First Artist",
            Album = "First Album",
            PlaybackState = MusicPlaybackState.Playing,
            ThumbnailBytes = braveIconBytes
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        fakeService.ThumbnailBytes = song1ArtworkBytes;
        await WaitUntilAsync(() => viewModel.CurrentCoverFingerprintForTesting == song1ArtworkFp, timeoutMs: 2200);
        Assert.Equal(braveIconFp, viewModel.SessionPlaceholderFingerprintForTesting);
        int decodeCountAfterSong1 = viewModel.DecodedCoverApplyCountForTesting;

        // Skip to Song 2: Brave immediately publishes Song 2's metadata with Brave's app icon as temporary thumbnail.
        fakeService.Title = "Second Song";
        fakeService.Artist = "Second Artist";
        fakeService.Album = "Second Album";
        fakeService.ThumbnailBytes = braveIconBytes;
        await viewModel.RefreshAsync();

        // Title & Artist update immediately, while Brave's temporary app icon is held (no browser-logo flash!).
        Assert.Equal("Second Song", viewModel.Title);
        Assert.Equal("Second Artist", viewModel.Artist);
        Assert.Equal(song1ArtworkFp, viewModel.CurrentCoverFingerprintForTesting);
        Assert.False(viewModel.HasAppliedCoverForCurrentTrackForTesting);
        Assert.Equal(decodeCountAfterSong1, viewModel.DecodedCoverApplyCountForTesting);

        // Song 2's real artwork finishes downloading 180ms later (again without needing a second MediaPropertiesChanged).
        await Task.Delay(180);
        fakeService.ThumbnailBytes = song2ArtworkBytes;

        await WaitUntilAsync(() => viewModel.CurrentCoverFingerprintForTesting == song2ArtworkFp, timeoutMs: 2200);
        Assert.True(viewModel.HasAppliedCoverForCurrentTrackForTesting);
        Assert.Equal(decodeCountAfterSong1 + 1, viewModel.DecodedCoverApplyCountForTesting);

        // Skip to Song 3 on the SAME album (initial Brave icon -> same song2ArtworkBytes):
        // neither flashes Brave's icon nor re-decodes identical album bytes.
        fakeService.Title = "Third Song Same Album";
        fakeService.ThumbnailBytes = braveIconBytes;
        await viewModel.RefreshAsync();
        Assert.Equal(song2ArtworkFp, viewModel.CurrentCoverFingerprintForTesting);
        Assert.False(viewModel.HasAppliedCoverForCurrentTrackForTesting);

        fakeService.ThumbnailBytes = song2ArtworkBytes;
        await WaitUntilAsync(() => viewModel.HasAppliedCoverForCurrentTrackForTesting, timeoutMs: 2200);
        Assert.Equal(song2ArtworkFp, viewModel.CurrentCoverFingerprintForTesting);
        Assert.Equal(decodeCountAfterSong1 + 1, viewModel.DecodedCoverApplyCountForTesting);
    }

    [Fact]
    public async Task ChromiumBrowserSession_CoverlessTabFallsBackToAppIconAfterHoldGrace()
    {
        byte[] braveIconBytes = CreateSyntheticImagePayload(seed: 0x33, length: 1024);
        byte[] song1ArtworkBytes = CreateSyntheticImagePayload(seed: 0xC1, length: 4096);
        ulong braveIconFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(braveIconBytes);
        ulong song1ArtworkFp = MusicWidgetViewModel.ComputeThumbnailFingerprint(song1ArtworkBytes);

        var fakeService = new FakeMusicSessionController
        {
            SessionId = MusicSessionService.CreateSessionId("brave.exe", 0),
            SourceApp = "brave.exe",
            Title = "Music Track",
            Artist = "Music Artist",
            PlaybackState = MusicPlaybackState.Playing,
            ThumbnailBytes = braveIconBytes
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        fakeService.ThumbnailBytes = song1ArtworkBytes;
        await WaitUntilAsync(() => viewModel.CurrentCoverFingerprintForTesting == song1ArtworkFp, timeoutMs: 2200);
        Assert.Equal(braveIconFp, viewModel.SessionPlaceholderFingerprintForTesting);

        // Switch to a coverless browser video that never publishes custom Media Session artwork.
        fakeService.Title = "Coverless Lecture";
        fakeService.Artist = "Channel";
        fakeService.Album = string.Empty;
        fakeService.ThumbnailBytes = braveIconBytes;
        await viewModel.RefreshAsync();

        Assert.False(viewModel.HasAppliedCoverForCurrentTrackForTesting);

        // Once PlaceholderCoverHoldGrace expires, DeskBox falls back cleanly to Brave's icon rather than staying stuck on Song 1's cover.
        await WaitUntilAsync(
            () => viewModel.HasAppliedCoverForCurrentTrackForTesting &&
                  viewModel.CurrentCoverFingerprintForTesting == braveIconFp,
            timeoutMs: 2500);
        Assert.Equal(braveIconFp, viewModel.CurrentCoverFingerprintForTesting);
    }

    [Fact]
    public void ComputeThumbnailFingerprint_DistinguishesFullStreamInteriorPixelDifferences()
    {
        byte[] imageA = new byte[65_536];
        byte[] imageB = new byte[65_536];
        Array.Fill(imageA, (byte)0x42);
        Array.Fill(imageB, (byte)0x42);

        // Mutate a single interior byte outside the first 64B, middle 64B, and trailing 64B slices.
        imageB[1024] = 0x99;

        ulong fpA = MusicWidgetViewModel.ComputeThumbnailFingerprint(imageA);
        ulong fpB = MusicWidgetViewModel.ComputeThumbnailFingerprint(imageB);
        Assert.NotEqual(0UL, fpA);
        Assert.NotEqual(0UL, fpB);
        Assert.NotEqual(fpA, fpB);
    }

    [Fact]
    public async Task MidFlightDebouncedTrackChangeCancelledByWindowHide_MarksDirtyAndRecoversOnReveal()
    {
        byte[] coverA = CreateSyntheticImagePayload(seed: 0x41, length: 2048);
        byte[] coverB = CreateSyntheticImagePayload(seed: 0x52, length: 2048);
        ulong fpA = MusicWidgetViewModel.ComputeThumbnailFingerprint(coverA);
        ulong fpB = MusicWidgetViewModel.ComputeThumbnailFingerprint(coverB);

        var fakeService = new FakeMusicSessionController
        {
            Title = "Song Before Hide",
            Artist = "Artist A",
            Album = "Album A",
            PlaybackState = MusicPlaybackState.Playing,
            ThumbnailBytes = coverA
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();
        Assert.Equal("Song Before Hide", viewModel.Title);
        Assert.Equal(fpA, viewModel.CurrentCoverFingerprintForTesting);
        Assert.True(viewModel.IsPlaying);

        // Song switches right before monitor occlusion / hide cancels the 220ms settle window.
        fakeService.Title = "Song During Hide";
        fakeService.Artist = "Artist B";
        fakeService.Album = "Album B";
        fakeService.PlaybackState = MusicPlaybackState.Paused;
        fakeService.ThumbnailBytes = coverB;
        fakeService.RaiseMediaPropertiesChanged();

        await Task.Delay(30);
        viewModel.OnWindowVisibilityChanged(false);
        await Task.Delay(260);

        // Reveal immediately (< 30s threshold): dirty flag must force immediate sync to Song B.
        viewModel.OnWindowVisibilityChanged(true);
        viewModel.OnWindowRevealCompleted();

        await WaitUntilAsync(
            () => viewModel.Title == "Song During Hide" &&
                  viewModel.CurrentCoverFingerprintForTesting == fpB &&
                  viewModel.PlaybackState == MusicPlaybackState.Paused,
            timeoutMs: 1500);
        Assert.Equal("Song During Hide", viewModel.Title);
        Assert.Equal("Artist B", viewModel.Artist);
        Assert.Equal(fpB, viewModel.CurrentCoverFingerprintForTesting);
        Assert.False(viewModel.IsPlaying);
    }

    [Fact]
    public async Task PostMemoryReclaimAndMissedSmtcEvents_ReconcilesStaleTrackCoverAndPlaybackState()
    {
        byte[] coverA = CreateSyntheticImagePayload(seed: 0x61, length: 2048);
        byte[] coverB = CreateSyntheticImagePayload(seed: 0x72, length: 2048);
        ulong fpA = MusicWidgetViewModel.ComputeThumbnailFingerprint(coverA);
        ulong fpB = MusicWidgetViewModel.ComputeThumbnailFingerprint(coverB);

        var fakeService = new FakeMusicSessionController
        {
            Title = "Track One",
            Artist = "Singer One",
            Album = "Record One",
            PlaybackState = MusicPlaybackState.Playing,
            ThumbnailBytes = coverA
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();
        Assert.Equal(fpA, viewModel.CurrentCoverFingerprintForTesting);
        Assert.True(viewModel.IsPlaying);

        // Simulate player switching track & pausing without firing SMTC push events during/after memory reclaim.
        fakeService.Title = "Track Two";
        fakeService.Artist = "Singer Two";
        fakeService.Album = "Record Two";
        fakeService.PlaybackState = MusicPlaybackState.Paused;
        fakeService.ThumbnailBytes = coverB;

        MemoryReclaimer.NotifyReclaimCompletedForTesting();

        await WaitUntilAsync(
            () => viewModel.Title == "Track Two" &&
                  viewModel.CurrentCoverFingerprintForTesting == fpB &&
                  viewModel.PlaybackState == MusicPlaybackState.Paused,
            timeoutMs: 1500);
        Assert.Equal("Track Two", viewModel.Title);
        Assert.Equal("Singer Two", viewModel.Artist);
        Assert.Equal(fpB, viewModel.CurrentCoverFingerprintForTesting);
        Assert.False(viewModel.IsPlaying);

        // Subsequent reconcile when state matches live session must be a no-op (no redundant cover decode).
        int decodesBeforeNoOp = viewModel.DecodedCoverApplyCountForTesting;
        await viewModel.ReconcileLiveSessionStateForTestingAsync();
        Assert.Equal(decodesBeforeNoOp, viewModel.DecodedCoverApplyCountForTesting);

        // Recreated session sharing the same SessionId or closed session must never reuse stale cached RCW.
        string sessionId = MusicSessionService.CreateSessionId("QQMusic.exe", 0);
        Assert.False(MusicSessionService.ShouldReuseCachedPreferredSession(
            hasPreviousSession: true,
            previousSessionId: sessionId,
            preferredSessionId: sessionId,
            matchesLiveEntryIdentity: false,
            isPreviousSessionClosed: false));
        Assert.False(MusicSessionService.ShouldReuseCachedPreferredSession(
            hasPreviousSession: true,
            previousSessionId: sessionId,
            preferredSessionId: sessionId,
            matchesLiveEntryIdentity: true,
            isPreviousSessionClosed: true));
        Assert.True(MusicSessionService.ShouldReuseCachedPreferredSession(
            hasPreviousSession: true,
            previousSessionId: sessionId,
            preferredSessionId: sessionId,
            matchesLiveEntryIdentity: true,
            isPreviousSessionClosed: false));
    }

    [Fact]
    public async Task VolumeRefreshAndSnapshot_NeverPushesDefaultHalfVolumeAndCoalescesConcurrentReads()
    {
        var fakeService = new FakeMusicSessionController
        {
            PlaybackState = MusicPlaybackState.Playing
        };
        var fakeVolume = new FakeMusicVolumeController
        {
            SystemVolume = 0.12,
            SessionVolume = 0.85,
            HasSessionVolume = true,
            HasSystemVolume = true,
            ReadDelayMs = 60
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService, fakeVolume);
        await viewModel.InitializeAsync();

        Assert.False(viewModel.HasReadSystemVolume);
        Assert.Equal(0, fakeVolume.SetSystemVolumeCallCount);
        Assert.Equal(0, fakeVolume.SetSessionVolumeCallCount);

        Task<bool> firstRefresh = viewModel.RefreshVolumeAsync();
        Task<bool> secondRefresh = viewModel.RefreshVolumeAsync();
        bool[] results = await Task.WhenAll(firstRefresh, secondRefresh);

        Assert.All(results, Assert.True);
        Assert.True(viewModel.HasReadSystemVolume);
        Assert.Equal(1, fakeVolume.GetVolumeCallCount);
        Assert.Equal(0, fakeVolume.SetSystemVolumeCallCount);
        Assert.Equal(0.12, viewModel.SystemVolume, precision: 3);
        Assert.Equal(0.85, viewModel.SessionVolume, precision: 3);

        // If endpoint snapshot temporarily fails, RefreshVolumeAsync reports false without clobbering SystemVolume or writing 0.5.
        fakeVolume.HasSystemVolume = false;
        fakeVolume.SystemVolume = 0.5;
        bool failedResult = await viewModel.RefreshVolumeAsync();
        Assert.False(failedResult);
        Assert.Equal(0, fakeVolume.SetSystemVolumeCallCount);
        Assert.Equal(0.12, viewModel.SystemVolume, precision: 3);
    }

    [Fact]
    public void NativeMusicVolumeSnapshot_RequiresSucceededSystemHResultBeforeReportingHasSystemVolume()
    {
        var succeeded = new MusicVolumeNativeCallResult(
            MusicVolumeNativeCallFailure.None,
            string.Empty,
            Status: 0,
            OperationHResult: 0,
            AttemptedPhases: 0x1F,
            MatchKind: 0,
            ComHResult: 0,
            CreateHResult: 0,
            DeviceHResult: 0,
            SystemHResult: 0,
            SessionHResult: 0,
            SystemVolume: 0.42,
            SessionVolume: 1.0,
            HasSessionVolume: true);
        var passThroughEndpoint = succeeded with
        {
            SystemHResult = unchecked((int)0x80070490),
            SystemVolume = 0.0
        };
        var failedCall = succeeded with
        {
            Failure = MusicVolumeNativeCallFailure.NativeFailure
        };

        Assert.True(MusicVolumeService.HasNativeSystemVolume(succeeded));
        Assert.False(MusicVolumeService.HasNativeSystemVolume(passThroughEndpoint));
        Assert.False(MusicVolumeService.HasNativeSystemVolume(failedCall));
    }

    [Fact]
    public async Task PlayingTimelineProbe_SkipsFullMediaPropertiesRpcWhenSteadyAndEscalatesOnSilentDivergence()
    {
        byte[] coverA = CreateSyntheticImagePayload(seed: 0x33, length: 2048);
        byte[] coverB = CreateSyntheticImagePayload(seed: 0x44, length: 2048);
        ulong fpB = MusicWidgetViewModel.ComputeThumbnailFingerprint(coverB);

        var fakeService = new FakeMusicSessionController
        {
            Title = "Steady Track",
            Artist = "Artist One",
            Album = "Album One",
            PlaybackState = MusicPlaybackState.Playing,
            Position = TimeSpan.FromSeconds(32),
            Duration = TimeSpan.FromMinutes(3),
            ThumbnailBytes = coverA
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        int infoCallsAfterInit = fakeService.GetCurrentSessionInfoCallCount;
        int timelineCallsAfterInit = fakeService.GetCurrentTimelineCallCount;

        // Steady playing heartbeat: lightweight timeline probe only, zero TryGetMediaPropertiesAsync / Thumbnail RCW churn.
        await viewModel.ProbeLiveTimelineStateForTestingAsync();
        Assert.Equal(timelineCallsAfterInit + 1, fakeService.GetCurrentTimelineCallCount);
        Assert.Equal(infoCallsAfterInit, fakeService.GetCurrentSessionInfoCallCount);

        // Silent unannounced track restart/skip to a new track of identical duration (position jumps back near 0:00).
        fakeService.Title = "Unannounced Next Song";
        fakeService.Artist = "Artist Two";
        fakeService.Position = TimeSpan.FromSeconds(1);
        fakeService.ThumbnailBytes = coverB;

        await viewModel.ProbeLiveTimelineStateForTestingAsync();
        await WaitUntilAsync(
            () => viewModel.Title == "Unannounced Next Song" &&
                  viewModel.CurrentCoverFingerprintForTesting == fpB,
            timeoutMs: 1500);
        Assert.Equal("Unannounced Next Song", viewModel.Title);
        Assert.Equal(fpB, viewModel.CurrentCoverFingerprintForTesting);
        Assert.True(fakeService.GetCurrentSessionInfoCallCount > infoCallsAfterInit);

        // Direct escalation contract checks (including seek-drag guard).
        var steadySnapshot = new MusicTimelineSnapshot(
            TimeSpan.FromSeconds(40),
            TimeSpan.FromMinutes(3),
            DateTimeOffset.UtcNow,
            PlaybackRate: 1.0,
            MusicPlaybackState.Playing);
        Assert.False(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Playing,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(41),
            isSeeking: false,
            steadySnapshot));
        Assert.False(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Playing,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(50),
            isSeeking: true,
            steadySnapshot with { Position = TimeSpan.FromSeconds(2) }));
        Assert.True(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Paused,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(41),
            isSeeking: false,
            steadySnapshot with { PlaybackState = MusicPlaybackState.Paused }));
        Assert.True(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Unknown,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(41),
            isSeeking: false,
            liveTimeline: null));

        // Minimized player leaves Position=40s and PositionUpdatedUtc=20s ago while local clock is at 60s:
        // extrapolated live position matches 60s, so probe must NOT unnecessarily escalate & reset.
        DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
        var staleTuplePlaying = new MusicTimelineSnapshot(
            TimeSpan.FromSeconds(40),
            TimeSpan.FromMinutes(3),
            nowUtc.AddSeconds(-20),
            PlaybackRate: 1.0,
            MusicPlaybackState.Playing);
        Assert.False(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Playing,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(60),
            isSeeking: false,
            staleTuplePlaying,
            nowUtc));

        // Fresh PositionUpdatedUtc reporting Position=2s against extrapolatedPosition=50s still escalates.
        Assert.True(MusicWidgetViewModel.ShouldEscalateTimelineProbeToFullReconcile(
            hasCurrentMediaInfo: true,
            currentPlaybackState: MusicPlaybackState.Playing,
            resolvedLivePlaybackState: MusicPlaybackState.Playing,
            currentEffectiveDuration: TimeSpan.FromMinutes(3),
            extrapolatedPosition: TimeSpan.FromSeconds(50),
            isSeeking: false,
            steadySnapshot with { Position = TimeSpan.FromSeconds(2), PositionUpdatedUtc = nowUtc },
            nowUtc));
    }

    private static byte[] CreateSyntheticImagePayload(byte seed, int length)
    {
        byte[] bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++)
        {
            bytes[i] = unchecked((byte)(seed * 31 + i * 17));
        }

        return bytes;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(35);
        }

        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    private static MusicWidgetViewModel CreateReadyMusicViewModel(
        FakeMusicSessionController fakeService,
        FakeMusicVolumeController? fakeVolume = null)
    {
        var config = new WidgetConfig
        {
            Id = "music-sync-test",
            WidgetKind = WidgetKind.Music,
            Name = "Music"
        };
        var vm = new MusicWidgetViewModel(
            config,
            fakeService,
            TestServices.CreateLocalizationService(),
            coverDecoder: static bytes =>
            {
                if (bytes is not { Length: > 0 })
                {
                    return Task.FromResult(new DecodedCoverResult(false, null, null));
                }

                Color color = Color.FromArgb(255, bytes[0], bytes[1 % bytes.Length], bytes[2 % bytes.Length]);
                return Task.FromResult(new DecodedCoverResult(true, null, color));
            },
            volumeController: fakeVolume);
        vm.OnWindowVisibilityChanged(true);
        vm.OnWindowRevealCompleted();
        return vm;
    }

    [Fact]
    public async Task CrossProcessIpcTimeout_TryAwaitWithTimeoutReturnsDefaultPromptlyWithoutHanging()
    {
        var neverCompletes = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        string? result = await MusicSessionService.TryAwaitWithTimeoutAsync(
            neverCompletes.Task,
            TimeSpan.FromMilliseconds(80));

        sw.Stop();
        Assert.Null(result);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"Expected fast timeout, took {sw.ElapsedMilliseconds}ms");
    }

    [Fact]
    public async Task ActivatedVisibleWindowBeforeRevealCompletion_SelfHealsAndSynchronizesMissedPlaybackEvent()
    {
        var fakeService = new FakeMusicSessionController
        {
            Title = "Initial Track",
            Artist = "Initial Artist",
            PlaybackState = MusicPlaybackState.Paused
        };
        var config = new WidgetConfig
        {
            Id = "music-reveal-self-heal",
            WidgetKind = WidgetKind.Music,
            Name = "Music"
        };
        using var viewModel = new MusicWidgetViewModel(
            config,
            fakeService,
            TestServices.CreateLocalizationService());

        await viewModel.InitializeAsync();
        viewModel.OnWindowVisibilityChanged(true);
        // Simulate _isWindowRevealCompleted stuck false while external player switched track and started playing.
        fakeService.Title = "Resumed Track";
        fakeService.PlaybackState = MusicPlaybackState.Playing;
        fakeService.RaisePlaybackInfoChanged();
        Assert.False(viewModel.IsPlaying);

        // Activating the visible widget self-heals reveal completion and immediately reconciles live state.
        viewModel.OnActivated();
        await WaitUntilAsync(() => viewModel.IsPlaying && viewModel.Title == "Resumed Track", timeoutMs: 1200);
        Assert.True(viewModel.IsPlaying);
        Assert.Equal("Resumed Track", viewModel.Title);
    }

    [Fact]
    public async Task PausedWidgetWithDroppedSmtcEvent_RecoversViaLightweightTimelineProbe()
    {
        var fakeService = new FakeMusicSessionController
        {
            Title = "Paused Song",
            Artist = "Singer",
            PlaybackState = MusicPlaybackState.Paused
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();
        Assert.False(viewModel.IsPlaying);

        // Player resumes externally and switches track, but Windows SMTC drops PlaybackInfoChanged & MediaPropertiesChanged.
        fakeService.Title = "Silently Resumed Song";
        fakeService.PlaybackState = MusicPlaybackState.Playing;

        await viewModel.ProbeLiveTimelineStateForTestingAsync();

        Assert.True(viewModel.IsPlaying);
        Assert.Equal("Silently Resumed Song", viewModel.Title);
    }

    [Fact]
    public void MonitorOcclusion_DoesCandidateOccludeMonitor_IgnoresSmallWindowWithStaleZoomedFlag()
    {
        IntPtr mon = (IntPtr)0x3001;
        var bounds = new MonitorOcclusionTracker.MonitorBounds(mon, 0, 0, 1920, 1080, 0, 0, 1920, 1040);
        var staleSmallZoomed = new MonitorOcclusionTracker.WindowOcclusionCandidate(
            (IntPtr)0x4001,
            mon,
            IsVisible: true,
            IsMinimized: false,
            IsCloaked: false,
            IsZoomed: true,
            IsDeskBoxWindow: false,
            IsToolOverlay: false,
            "CustomBorderlessPlayer",
            Left: 100,
            Top: 100,
            Right: 520,
            Bottom: 420);
        Assert.False(MonitorOcclusionTracker.DoesCandidateOccludeMonitor(staleSmallZoomed, bounds));
    }

    [Fact]
    public async Task MediaServiceUnavailable_SurfacesDegradedStateAndManualRetryRecovers()
    {
        var fakeService = new FakeMusicSessionController
        {
            Title = "Recovered Song",
            Artist = "Recovered Artist",
            PlaybackState = MusicPlaybackState.Playing,
            ConnectionState = MediaSessionConnectionState.Healthy
        };
        using var viewModel = CreateReadyMusicViewModel(fakeService);
        await viewModel.InitializeAsync();

        Assert.False(viewModel.IsMediaServiceUnavailable);
        Assert.Equal(Visibility.Collapsed, viewModel.MediaServiceUnavailableVisibility);

        fakeService.ConnectionState = MediaSessionConnectionState.Unavailable;
        fakeService.RaiseConnectionStateChanged();

        Assert.True(viewModel.IsMediaServiceUnavailable);
        Assert.Equal(Visibility.Visible, viewModel.MediaServiceUnavailableVisibility);
        Assert.Equal(viewModel.MediaServiceUnavailableText, viewModel.StatusText);

        await viewModel.RetryMediaServiceConnectionAsync();

        Assert.Equal(1, fakeService.RetryConnectionCallCount);
        Assert.False(viewModel.IsMediaServiceUnavailable);
        Assert.Equal(Visibility.Collapsed, viewModel.MediaServiceUnavailableVisibility);
        Assert.Equal("Recovered Song", viewModel.Title);
    }

    private sealed class FakeMusicVolumeController : IMusicVolumeController
    {
        public double SystemVolume { get; set; } = 0.25;
        public bool HasSystemVolume { get; set; } = true;
        public bool HasSessionVolume { get; set; }
        public double SessionVolume { get; set; } = 1.0;
        public Task<bool>? Gate { get; set; }
        public string? LastWriteApp { get; private set; }
        public int ReadDelayMs { get; set; }
        public int GetVolumeCallCount { get; private set; }
        public int SetSystemVolumeCallCount { get; private set; }
        public int SetSessionVolumeCallCount { get; private set; }

        public async Task<MusicVolumeSnapshot> GetVolumeAsync(
            string sourceAppUserModelId,
            string sourceDisplayName)
        {
            GetVolumeCallCount++;
            if (ReadDelayMs > 0)
            {
                await Task.Delay(ReadDelayMs);
            }

            return new MusicVolumeSnapshot(
                SystemVolume,
                SessionVolume,
                HasSessionVolume,
                HasSystemVolume);
        }

        public Task<double> GetSystemMasterVolumeAsync() =>
            Task.FromResult(SystemVolume);

        public Task<bool> TrySetSystemMasterVolumeAsync(double volume)
        {
            SetSystemVolumeCallCount++;
            SystemVolume = Math.Clamp(volume, 0.0, 1.0);
            return Task.FromResult(true);
        }

        public Task<bool> TrySetSessionVolumeAsync(
            string sourceAppUserModelId,
            string sourceDisplayName,
            double volume)
        {
            SetSessionVolumeCallCount++;
            LastWriteApp = sourceAppUserModelId;
            SessionVolume = Math.Clamp(volume, 0.0, 1.0);
            return Gate ?? Task.FromResult(true);
        }
    }

    private sealed class FakeMusicSessionController : IMusicSessionController
    {
        public Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;
        public Func<Task>? DelayNextInfo { get; set; }
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string SessionId { get; set; } = MusicSessionService.CreateSessionId("cloudmusic.exe", 0);
        public string SourceApp { get; set; } = "cloudmusic.exe";
        public string Title { get; set; } = "Test Song";
        public string Artist { get; set; } = "Test Artist";
        public string Album { get; set; } = "Test Album";
        public MusicPlaybackState PlaybackState { get; set; } = MusicPlaybackState.Paused;
        public TimeSpan Position { get; set; } = TimeSpan.FromSeconds(10);
        public TimeSpan Duration { get; set; } = TimeSpan.FromMinutes(3);
        public bool CanPlay { get; set; } = true;
        public bool CanPause { get; set; } = true;
        public bool UpdateStateImmediatelyOnCommand { get; set; } = true;
        public bool AcceptTransportCommands { get; set; } = true;
        public byte[]? ThumbnailBytes { get; set; }
        public MediaSessionConnectionState ConnectionState { get; set; } = MediaSessionConnectionState.Healthy;
        public bool RetryConnectionResult { get; set; } = true;
        public int PlayCallCount { get; private set; }
        public int PauseCallCount { get; private set; }
        public int RetryConnectionCallCount { get; private set; }
        public int GetCurrentSessionInfoCallCount { get; private set; }
        public int GetCurrentTimelineCallCount { get; private set; }

        public event EventHandler? SessionsChanged;
        public event EventHandler? CurrentSessionChanged;
        public event EventHandler? PlaybackInfoChanged;
        public event EventHandler? MediaPropertiesChanged;
        public event EventHandler? TimelinePropertiesChanged;
        public event EventHandler? ConnectionStateChanged;

        public Func<Task>? OnInitialize { get; set; }
        public Task InitializeAsync() => OnInitialize?.Invoke() ?? Task.CompletedTask;

        public Task<bool> RetryConnectionAsync()
        {
            RetryConnectionCallCount++;
            if (RetryConnectionResult)
            {
                ConnectionState = MediaSessionConnectionState.Healthy;
            }

            return Task.FromResult(RetryConnectionResult);
        }

        public IReadOnlyList<MusicSessionOption> GetSessionOptions() =>
        [
            new MusicSessionOption(SessionId, SourceApp, "网易云音乐", PlaybackState, IsSystemCurrent: true)
        ];

        public Task<MusicSessionInfo?> GetCurrentSessionInfoAsync(
            string? preferredSessionId = null,
            ulong knownCoverFingerprint = 0)
        {
            GetCurrentSessionInfoCallCount++;
            ulong fp = ThumbnailBytes is { Length: > 0 }
                ? MusicWidgetViewModel.ComputeThumbnailFingerprint(ThumbnailBytes)
                : 0;
            bool unchanged = fp != 0 && knownCoverFingerprint != 0 && fp == knownCoverFingerprint;
            var info = new MusicSessionInfo(
                SessionId,
                SourceApp,
                "网易云音乐",
                Title,
                Artist,
                Album,
                PlaybackState,
                Position,
                Duration,
                UtcNow(),
                PlaybackRate: 1.0,
                CanPlay,
                CanPause,
                CanGoPrevious: true,
                CanGoNext: true,
                CanSeek: true,
                CanChangeShuffle: true,
                CanChangeRepeat: true,
                MusicPlaybackMode.Normal,
                ThumbnailBytes: unchanged ? null : ThumbnailBytes,
                ThumbnailFingerprint: fp,
                ThumbnailUnchanged: unchanged,
                ThumbnailContentType: ThumbnailBytes is { Length: > 0 } ? "image/png" : null);
            var delay = DelayNextInfo;
            DelayNextInfo = null;
            return delay is null ? Task.FromResult<MusicSessionInfo?>(info) : WaitForInfoAsync(delay, info);
        }

        private static async Task<MusicSessionInfo?> WaitForInfoAsync(Func<Task> delay, MusicSessionInfo info)
        {
            await delay();
            return info;
        }

        public Task<MusicThumbnailSnapshot?> GetCurrentThumbnailAsync(
            string? preferredSessionId = null,
            ulong knownCoverFingerprint = 0)
        {
            if (ThumbnailBytes is null || ThumbnailBytes.Length == 0)
            {
                return Task.FromResult<MusicThumbnailSnapshot?>(null);
            }

            ulong fp = MusicWidgetViewModel.ComputeThumbnailFingerprint(ThumbnailBytes);
            bool unchanged = knownCoverFingerprint != 0 && fp == knownCoverFingerprint;
            return Task.FromResult<MusicThumbnailSnapshot?>(new MusicThumbnailSnapshot(
                unchanged ? null : ThumbnailBytes,
                fp,
                unchanged,
                "image/png"));
        }

        public Task<MusicTimelineSnapshot?> GetCurrentTimelineAsync(string? preferredSessionId = null)
        {
            GetCurrentTimelineCallCount++;
            return Task.FromResult<MusicTimelineSnapshot?>(new MusicTimelineSnapshot(
                Position,
                Duration,
                DateTimeOffset.UtcNow,
                PlaybackRate: 1.0,
                PlaybackState) { SessionId = SessionId });
        }

        public Task<MusicPlaybackSnapshot?> GetCurrentPlaybackAsync(string? preferredSessionId = null) =>
            Task.FromResult<MusicPlaybackSnapshot?>(new MusicPlaybackSnapshot(
                PlaybackState,
                PlaybackRate: 1.0,
                CanPlay,
                CanPause,
                CanGoPrevious: true,
                CanGoNext: true,
                CanSeek: true,
                CanChangeShuffle: true,
                CanChangeRepeat: true,
                MusicPlaybackMode.Normal) { SessionId = SessionId });

        public Task<bool> TrySetPreferredSessionAsync(string sessionId) => Task.FromResult(true);

        public Task<bool> TryPlayAsync(string? sessionId)
        {
            PlayCallCount++;
            if (AcceptTransportCommands && UpdateStateImmediatelyOnCommand)
            {
                PlaybackState = MusicPlaybackState.Playing;
            }

            return Task.FromResult(AcceptTransportCommands);
        }

        public Task<bool> TryPauseAsync(string? sessionId)
        {
            PauseCallCount++;
            if (AcceptTransportCommands && UpdateStateImmediatelyOnCommand)
            {
                PlaybackState = MusicPlaybackState.Paused;
            }

            return Task.FromResult(AcceptTransportCommands);
        }

        public Task<bool> TryTogglePlayPauseAsync(string? sessionId) =>
            PlaybackState == MusicPlaybackState.Playing
                ? TryPauseAsync(sessionId)
                : TryPlayAsync(sessionId);

        public Task<bool> TryPreviousAsync(string? sessionId) => Task.FromResult(AcceptTransportCommands);

        public Task<bool> TryNextAsync(string? sessionId) => Task.FromResult(AcceptTransportCommands);

        public Task<bool> TrySeekAsync(string? sessionId, TimeSpan position)
        {
            if (AcceptTransportCommands)
            {
                Position = position;
            }

            return Task.FromResult(AcceptTransportCommands);
        }

        public Task<bool> TryChangePlaybackModeAsync(string? sessionId, MusicPlaybackMode playbackMode) =>
            Task.FromResult(AcceptTransportCommands);

        public void RaisePlaybackInfoChanged() => PlaybackInfoChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseTimelinePropertiesChanged() => TimelinePropertiesChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseSessionsChanged() => SessionsChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseCurrentSessionChanged() => CurrentSessionChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseMediaPropertiesChanged() => MediaPropertiesChanged?.Invoke(this, EventArgs.Empty);

        public void RaiseConnectionStateChanged() => ConnectionStateChanged?.Invoke(this, EventArgs.Empty);

        public void Dispose() => Disposed.TrySetResult();
    }
}
