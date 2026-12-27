using DeskBox.Contracts;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Lyrics;

namespace DeskBox.Tests;

public sealed class MusicWidgetActivationTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("deskbox-music-activation-");

    private (SettingsService Settings, WidgetManager Manager) CreateManager(
        Func<IReadOnlyList<DetectedPlayerLyricsCache>> detect)
    {
        var settings = new SettingsService(Path.Combine(_root.FullName, "settings"));
        var files = new FileService();
        var manager = new WidgetManager(
            settings, files, TestOrganizerServices.Create(settings, files), new ThemeService(settings),
            new QuickCaptureService(new QuickCaptureStore(Path.Combine(_root.FullName, "capture"))),
            () => _root.FullName, recycleManagedFolderDeletes: false)
        {
            DetectMusicLyricsFolders = detect
        };
        return (settings, manager);
    }

    [Fact]
    public async Task EachEnable_DiscoversNewCachesAndPersistsWithoutEditingExistingChoices()
    {
        int scans = 0;
        string drive = _root.FullName;
        string qq = Directory.CreateDirectory(Path.Combine(drive, "QQMusicCache", "QQMusicLyricNew")).FullName;
        (var settings, var manager) = CreateManager(() =>
        {
            Interlocked.Increment(ref scans);
            return LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(drive, drive, drive, [drive]);
        });
        var music = settings.Settings.Music;
        music.MusicLocalLyricsFolder = @"D:\Manual";
        music.MusicSpectrumStyle = MusicSpectrumStyles.Auto;
        music.MusicSpectrumLiveAudioCapture = false;
        await manager.SetFeatureWidgetEnabledAsync(WidgetKind.Music, true, reveal: false);
        Assert.Equal(1, scans);
        Assert.Equal($@"D:\Manual;{qq}", music.MusicLocalLyricsFolder);

        await manager.SetFeatureWidgetEnabledAsync(WidgetKind.Music, false);
        Assert.Equal(1, scans);
        string kugou = Directory.CreateDirectory(Path.Combine(drive, "KuGou", "Lyric")).FullName;
        await manager.SetFeatureWidgetEnabledAsync(WidgetKind.Music, true, reveal: false);
        Assert.Equal(2, scans);
        var reload = new SettingsService(Path.Combine(drive, "settings"));
        await reload.LoadAsync();
        Assert.Equal($@"D:\Manual;{qq};{kugou}", reload.Settings.Music.MusicLocalLyricsFolder);
        Assert.Equal(MusicSpectrumStyles.Auto, reload.Settings.Music.MusicSpectrumStyle);
        Assert.False(reload.Settings.Music.MusicSpectrumLiveAudioCapture);
    }

    [Fact]
    public async Task CacheDetectionFailure_DoesNotBlockEnablingOrEraseManualFolders()
    {
        (var settings, var manager) = CreateManager(() => throw new IOException("Unavailable player cache"));
        settings.Settings.Music.MusicLocalLyricsFolder = @"D:\Manual";
        await manager.SetFeatureWidgetEnabledAsync(WidgetKind.Music, true, reveal: false);
        Assert.True(FeatureWidgetSettings.IsEnabled(settings.Settings, WidgetKind.Music));
        Assert.Equal(@"D:\Manual", settings.Settings.Music.MusicLocalLyricsFolder);
    }

    [Fact]
    public async Task InFlightScan_DoesNotUndoUserClear()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        (var settings, var manager) = CreateManager(() =>
        {
            started.TrySetResult();
            resume.Wait(TimeSpan.FromSeconds(5));
            return [new(DetectedLyricsPlayerKind.QqMusic, @"D:\Auto")];
        });
        settings.Settings.Music.MusicLocalLyricsFolder = @"D:\Manual";
        var enabling = manager.SetFeatureWidgetEnabledAsync(WidgetKind.Music, true, reveal: false);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        settings.Settings.Music.MusicLocalLyricsFolder = string.Empty;
        resume.Set();
        await enabling;
        Assert.Empty(settings.Settings.Music.MusicLocalLyricsFolder);
    }

    [Fact]
    public void DuplicateScan_PreservesOriginalSeparatorsAndSpelling()
    {
        const string original = @"D:\Manual； C:\QQLyrics\";
        var known = new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.QqMusic, @"c:\qqlyrics");
        Assert.Equal(original, LocalLyricsFolderList.MergeDetected(original, [known]));
        Assert.Equal(original, LocalLyricsFolderList.MergeDetected(original, []));
    }

    public void Dispose() => _root.Delete(recursive: true);
}
