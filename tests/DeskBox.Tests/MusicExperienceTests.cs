using System.Net;
using DeskBox.Contracts;
using DeskBox.Controls.WidgetContents;
using DeskBox.Features.Music;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Audio;
using DeskBox.Services.Lyrics;
using DeskBox.Services.Media;

namespace DeskBox.Tests;

public sealed class MusicExperienceTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("deskbox-music-experience-");
    private const string Artist = "Probe Artist";
    private static LyricsQuery Studio => new("Sample track", Artist, "Album", TimeSpan.FromSeconds(184));

    public void Dispose() => _root.Delete(true);

    [Theory]
    [InlineData("SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify", "Spotify")]
    [InlineData("AppleInc.AppleMusicWin_nzyj5cx40ttqa!App", "Apple Music")]
    [InlineData("iTunes.exe", "iTunes")]
    [InlineData("Cider.exe", "Cider")]
    [InlineData("Amazon Music.exe", "Amazon Music")]
    [InlineData("Deezer.exe", "Deezer")]
    [InlineData("TIDAL.exe", "TIDAL")]
    [InlineData("Qobuz.exe", "Qobuz")]
    [InlineData("SoundCloud.exe", "SoundCloud")]
    [InlineData("Pandora.exe", "Pandora")]
    [InlineData("YouTube Music.exe", "YouTube Music")]
    [InlineData("YTMDESKTOP.exe", "YouTube Music")]
    [InlineData("MusicBee.exe", "MusicBee")]
    [InlineData("foobar2000.exe", "foobar2000")]
    [InlineData("AIMP.exe", "AIMP")]
    [InlineData("vlc.exe", "VLC")]
    [InlineData("Plexamp.exe", "Plexamp")]
    [InlineData("MediaMonkey.exe", "MediaMonkey")]
    [InlineData("Microsoft.ZuneMusic_8wekyb3d8bbwe!Microsoft.ZuneMusic", "Windows Media Player")]
    public async Task OverseasPlayers_ProvideConsistentLocalLyricLookup(string app, string name)
    {
        Assert.Equal(name, MusicSessionService.GetSourceDisplayName(app));
        var song = MusicTrackMetadata.ForLyrics(app, Artist + " - " + Studio.Title, Artist, Studio.Album, Studio.Duration);
        Assert.Equal(Studio, song);
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "Probe Artist - Sample track.lrc"), "[00:01.20]test marker");
        var client = new FakeLyrics();
        var result = await Service(client).LookupAsync(song, _root.FullName, false, default);
        Assert.Equal("test marker", Assert.Single(result.Document.Lines).PrimaryText);
        Assert.Empty(client.Calls);
    }

    [Theory]
    [InlineData("chrome.exe", "Sample track (Official Video) - YouTube", "Probe Artist - Topic")]
    [InlineData("msedge.exe", "Probe Artist – Sample track [Official Music Video]", "Probe ArtistVEVO")]
    [InlineData("YouTube Music.exe", "Sample track (Lyrics)", "Probe Artist • Album")]
    [InlineData("Spotify.exe", "Sample track | Spotify", Artist)]
    [InlineData("Tidal.exe", "Sample track - Probe Artist", Artist)]
    [InlineData("SoundCloud.exe", "Probe Artist — Sample track", "")]
    public async Task BrowserAndStreamingClients_NormalizeWithoutChangingVersion(string app, string title, string artist)
    {
        var song = MusicTrackMetadata.ForLyrics(app, title, artist, Studio.Album, Studio.Duration);
        Assert.Equal(Studio, song);
        var client = new FakeLyrics();
        var doc = await Service(client).ResolveLyricsAsync(song, null);
        Assert.True(doc.HasSyncedLines);
        Assert.Contains("track_name=Sample%20track&artist_name=Probe%20Artist", Assert.Single(client.Calls));
        var live = MusicTrackMetadata.ForLyrics(app, "Sample track - Live", artist, Studio.Album, Studio.Duration);
        Assert.Equal("Sample track - Live", live.Title);
    }

    [Fact]
    public async Task NetworkFailure_IsRetryable_AndRematchBypassesNegativeCache()
    {
        var client = new FakeLyrics { Response = HttpStatusCode.ServiceUnavailable };
        var svc = Service(client);
        Assert.True((await svc.LookupAsync(Studio, "", false, default)).NetworkError);
        client.Response = HttpStatusCode.NotFound;
        var miss = await svc.LookupAsync(Studio, "", false, default);
        Assert.False(miss.NetworkError);
        Assert.False(miss.Document.HasSyncedLines);
        int requests = client.Calls.Count;
        client.Response = HttpStatusCode.OK;
        Assert.False((await svc.ResolveLyricsAsync(Studio, null)).HasSyncedLines);
        Assert.Equal(requests, client.Calls.Count);
        Assert.True((await svc.LookupAsync(Studio, "", true, default)).Document.HasSyncedLines);
        Assert.Equal(requests + 1, client.Calls.Count);
    }

    [Fact]
    public async Task FileOverrideAndOffsets_AreScopedToTheRecordingAndSurviveRestart()
    {
        string file = Path.Combine(_root.FullName, "user selection.lrc");
        await File.WriteAllTextAsync(file, "[00:05.00]manual marker");
        var client = new FakeLyrics();
        var svc = Service(client);
        Assert.NotNull(await svc.SelectFileAsync(Studio, file, default));
        await Task.WhenAll(svc.AdjustUserOffsetAsync(Studio, 500), svc.AdjustUserOffsetAsync(Studio, 500));
        svc = Service(client);
        var reloaded = await svc.ResolveLyricsAsync(Studio, "");
        Assert.Equal(1000, reloaded.UserOffsetMs);
        Assert.Equal("manual marker", Assert.Single(reloaded.Lines).PrimaryText);
        Assert.Empty(client.Calls);
        var live = Studio with { Title = "Sample track (Live)", Duration = TimeSpan.FromSeconds(259) };
        var other = await svc.ResolveLyricsAsync(live, null);
        Assert.False(other.HasSyncedLines);
        Assert.Equal(0, other.UserOffsetMs);
        Assert.NotEmpty(client.Calls);
        Assert.NotEqual(LyricsCacheStore.VersionKey(Studio), LyricsCacheStore.VersionKey(live));
        Assert.NotEqual(LyricsCacheStore.VersionKey(Studio), LyricsCacheStore.VersionKey(Studio with { Album = "Another" }));
        Assert.NotEqual(LyricsCacheStore.VersionKey(Studio), LyricsCacheStore.VersionKey(Studio with { Duration = live.Duration }));
        Assert.Equal(0, await svc.AdjustUserOffsetAsync(Studio, 0, true));
        Assert.Equal("online marker", Assert.Single((await svc.LookupAsync(Studio, "", true, default)).Document.Lines).PrimaryText);
        Assert.Equal(0, (await Service(client).ResolveLyricsAsync(Studio, "")).UserOffsetMs);
    }

    [Fact]
    public async Task LateSidecar_CanRecoverWithoutSecondNetworkRequest()
    {
        var client = new FakeLyrics { Response = HttpStatusCode.NotFound };
        var svc = Service(client);
        Assert.False((await svc.ResolveLyricsAsync(Studio, _root.FullName)).HasSyncedLines);
        var count = client.Calls.Count;
        await File.WriteAllTextAsync(Path.Combine(_root.FullName, "Sample track.lrc"), "[00:03.00]late marker");
        var doc = await svc.RetryLocalAsync(Studio, _root.FullName, default);
        Assert.True(doc?.HasSyncedLines);
        Assert.Equal(count, client.Calls.Count);
    }

    [Fact]
    public void SourcePolicy_SmartResistsBrowserInterruption_SystemFollows_PinRebinds()
    {
        MusicSessionOption previous = new("spotify-0", "Spotify.exe", "Spotify", MusicPlaybackState.Playing, false);
        MusicSessionOption browser = new("chrome-1", "chrome.exe", "Chrome", MusicPlaybackState.Playing, true);
        MusicSessionOption next = previous with { SessionId = "spotify-8", PlaybackState = MusicPlaybackState.Paused };
        Assert.Equal("spotify-0", MusicSourceSelection.Resolve("Smart", "", "spotify-0", [browser, previous]));
        Assert.Equal("spotify-0", MusicSourceSelection.Resolve("Smart", "", null, [browser, previous]));
        Assert.Null(MusicSourceSelection.Resolve("System", "", previous.SessionId, [browser, previous]));
        Assert.Null(MusicSourceSelection.Resolve("Smart", "", null, [browser, next]));
        Assert.Null(MusicSourceSelection.Resolve("Pinned", "Spotify.exe", previous.SessionId, [browser]));
        Assert.Equal("spotify-8", MusicSourceSelection.Resolve("Pinned", "spotify.exe", previous.SessionId, [browser, next]));
        Assert.Equal("chrome-1", MusicSourceSelection.Resolve("Pinned", "chrome.exe", "chrome-1",
            [browser with { SessionId = "chrome-0" }, browser]));
    }

    [Fact]
    public async Task PreferencesAndFolderRemovals_PersistUntilExplicitRescan()
    {
        var settings = new SettingsService(_root.FullName);
        var port = new FeatureWidgetsSettingsCoordinator(settings);
        var editor = new MusicSettingsViewModel(port, key => key);
        editor.SpectrumIntensity = "Strong";
        port.SetMusicSource("Pinned", "Tidal.exe");
        editor.AddManualFolder(@"D:\Keep");
        var cache = new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.QqMusic, @"D:\Cache");
        editor.AutoDetectLocalLyricsFolders(() => [cache]);
        Assert.True(editor.Locations.IsAutomatic(cache.FolderPath));
        Assert.False(editor.Locations.IsAutomatic(@"D:\Keep"));
        editor.RemoveFolder(cache.FolderPath);
        await settings.SaveAsync();
        var restored = new SettingsService(_root.FullName);
        await restored.LoadAsync();
        var m = restored.Settings.Music;
        Assert.Equal(cache.FolderPath, m.MusicIgnoredLyricsFolders);
        Assert.Equal("Strong", m.MusicSpectrumIntensity);
        Assert.Equal("Tidal.exe", m.MusicPinnedSourceAppId);
        Assert.Equal("Pinned", m.MusicSourceMode);
        Assert.Equal(@"D:\Keep", m.Locations().Reconcile([cache]).All);
        var recovered = m.Locations().Reconcile([cache], explicitRescan: true);
        Assert.True(recovered.IsAutomatic(cache.FolderPath));
        Assert.Equal(@"D:\Keep", recovered.Reconcile([], [cache.FolderPath, @"D:\Keep"]).All);
        var manual = recovered.AddManual(cache.FolderPath);
        Assert.Equal(manual, manual.Reconcile([], [cache.FolderPath]));
    }

    [Fact]
    public void Discovery_UsesBoundedPlayerFoldersAndProtectsManualPaths()
    {
        foreach (string folder in new[] { "foobar2000-v2", "MusicBee", "AIMP" })
            Directory.CreateDirectory(Path.Combine(_root.FullName, folder, "lyrics"));
        var matches = LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(_root.FullName, _root.FullName, _root.FullName, []);
        Assert.Equal(3, matches.Count);
        var locations = new LyricsLocations("", "", "").Reconcile(matches);
        string path = matches[0].FolderPath;
        Directory.Delete(path);
        var missing = MusicLyricsDiscovery.MissingAutomaticFolders(locations);
        Assert.Equal(path, Assert.Single(missing));
        Assert.False(MusicLyricsDiscovery.IsLocalDirectoryPath(@"\\server\share"));
        Assert.False(MusicLyricsDiscovery.IsLocalDirectoryPath(@"C:\"));
        Assert.False(locations.Reconcile([], missing).IsAutomatic(path));
    }

    [Fact]
    public void Interlude_RespectsOffsetAndPlaybackRateAndReturnsForNextLine()
    {
        var doc = LrcParser.Parse("[00:01.00]a\n[00:21.00]b", TimeSpan.FromSeconds(56), 500);
        Assert.Equal(TimeSpan.FromSeconds(3.5), doc.GetNextTransitionDelay(TimeSpan.FromSeconds(1.5), 2));
        Assert.True(doc.IsInterlude(0, TimeSpan.FromSeconds(8.5)));
        Assert.False(doc.IsInterlude(1, TimeSpan.FromSeconds(21.5)));
        Assert.Equal(TimeSpan.FromSeconds(13), doc.GetNextTransitionDelay(TimeSpan.FromSeconds(8.5), 1));
    }

    [Fact]
    public void Silk_SoftStandardStrongPreserveSilenceDynamicsAndBounds()
    {
        float[] signal = new float[24];
        float[] targets = new float[27];
        MusicSpectrumDynamics.Shape(signal, targets, 1.32f, true);
        Assert.All(targets, x => Assert.Equal(0f, x));
        signal[2] = 0.95f;
        signal[11] = 0.65f;
        signal[21] = 0.8f;
        float previous = 0;
        foreach (string level in new[] { "Soft", "Standard", "Strong" })
        {
            Array.Fill(targets, 0.7f);
            var (bass, high) = MusicSpectrumDynamics.Shape(signal, targets, MusicSpectrumDynamics.Gain(level), true);
            Assert.True(targets[13] > previous && targets[13] > targets[0]);
            Assert.True(bass > 0 && high > 0);
            Assert.All(targets, x => Assert.InRange(x, 0f, 1f));
            previous = targets[13];
        }
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; ++i) MusicSpectrumDynamics.Shape(signal, targets, 1f, true);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - start);
    }

    [Fact]
    public async Task LegacyOffset_MovesToCompatibleVersionOnceAndCanBeReset()
    {
        string root = Path.Combine(_root.FullName, "cache", "lyrics");
        var store = new LyricsCacheStore(root);
        string oldKey = LyricsCacheStore.ComputeCacheKey(Studio.Title, Studio.Artist);
        await store.UpdateUserOffsetAsync(oldKey, 500);
        var live = Studio with { Title = Studio.Title + " (Live)" };
        Assert.Equal(0, await store.TrackOffsetAsync(live, LyricsCacheStore.VersionKey(live), default));
        string key = LyricsCacheStore.VersionKey(Studio);
        Assert.Equal(500, await store.TrackOffsetAsync(Studio, key, default));
        await store.UpdateUserOffsetAsync(key, 0, reset: true);
        Assert.Equal(0, await new LyricsCacheStore(root).TrackOffsetAsync(Studio, key, default));
    }

    [Fact]
    public void Migration_KeepsExistingFoldersManualAndRespectsDisabledLiveSpectrum()
    {
        var settings = new AppSettings { SchemaVersion = 23 };
        settings.Music.MusicLocalLyricsFolder = @"D:\Custom";
        settings.Music.MusicSpectrumLiveAudioCapture = false;
        var (migrated, applied) = new SettingsMigrationPipeline().RunMigrationsOnCopy(settings);
        Assert.True(applied);
        Assert.Equal(24, migrated.SchemaVersion);
        Assert.False(migrated.Music.MusicSpectrumLiveAudioCapture);
        Assert.Equal("Smart", migrated.Music.MusicSourceMode);
        Assert.Equal("Standard", migrated.Music.MusicSpectrumIntensity);
        Assert.Equal(@"D:\Custom", migrated.Music.Locations().Reconcile([], [@"D:\Custom"]).All);
    }

    [Theory]
    [InlineData(false, false, "None")]
    [InlineData(true, false, "Player")]
    [InlineData(false, true, "System")]
    [InlineData(true, true, "Player")]
    public void VolumeWheel_IgnoresGapAndOnlyTargetsHoveredRow(bool player, bool system, string target) =>
        Assert.Equal(target, MusicWidgetContent.ResolveVolumeWheelRow(player, system).ToString());

    private LyricsService Service(FakeLyrics handler) => new(
        new LyricsCacheStore(Path.Combine(_root.FullName, "cache", "lyrics")),
        new LrclibLyricsProvider(new HttpClient(handler)));

    private sealed class FakeLyrics : HttpMessageHandler
    {
        internal List<string> Calls { get; } = [];
        internal HttpStatusCode Response = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add(request.RequestUri!.Query);
            const string mock = """[{"trackName":"Sample track","artistName":"Probe Artist","albumName":"Album","duration":184,"syncedLyrics":"[00:02.00]online marker"}]""";
            return Task.FromResult(new HttpResponseMessage(Response) { Content = new StringContent(mock) });
        }
    }
}
