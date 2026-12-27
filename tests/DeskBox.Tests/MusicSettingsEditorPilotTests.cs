using DeskBox.Contracts;
using DeskBox.Features.Music;
using DeskBox.Models;
using DeskBox.Services;
using DeskBox.Services.Lyrics;

namespace DeskBox.Tests;

/// <summary>
/// Pilot batch for retiring the settings shell's binding facade: the music
/// section is the first section re-bound to its own Features editor through
/// a section-level DataContext switch. These tests pin both the editor's
/// behavior (read snapshot projection, write-through, no write-back on
/// external sync, localization refresh) and the migration pattern itself
/// (XAML paths, AOT bridge, window wiring, facade removal) so later batches
/// can copy the shape instead of re-deriving it.
/// </summary>
public sealed class MusicSettingsEditorPilotTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(), "DeskBox.Tests", Guid.NewGuid().ToString("N"));

    private static readonly Func<string, string> PassthroughLocalize = static key => key;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static (SettingsService Settings, MusicSettingsViewModel Editor) CreateEditor(
        string root,
        Action<SettingsService>? arrange = null)
    {
        var settings = new SettingsService(root);
        arrange?.Invoke(settings);
        var coordinator = new FeatureWidgetsSettingsCoordinator(settings);
        return (settings, new MusicSettingsViewModel(coordinator, PassthroughLocalize));
    }

    [Fact]
    public void Defaults_EnableLyricsAndLiveSilkSpectrum_InSettingsAndBothResetPaths()
    {
        (SettingsService settings, MusicSettingsViewModel editor) = CreateEditor(_root);

        Assert.True(settings.Settings.Music.MusicShowLyrics);
        Assert.True(settings.Settings.Music.MusicShowCapsuleLyrics);
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, settings.Settings.Music.MusicSpectrumStyle);
        Assert.True(settings.Settings.Music.MusicSpectrumLiveAudioCapture);
        Assert.True(editor.ShowLyrics);
        Assert.True(editor.ShowCapsuleLyrics);
        Assert.True(editor.IsSpectrumEnabled);
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, editor.SpectrumStyle);
        Assert.True(editor.SpectrumLiveAudioCapture);

        editor.SpectrumLiveAudioCapture = false;
        Assert.False(settings.Settings.Music.MusicSpectrumLiveAudioCapture);
        editor.SpectrumStyle = MusicSpectrumStyles.Off;
        Assert.False(editor.IsSpectrumEnabled);

        var coordinator = new FeatureWidgetsSettingsCoordinator(settings);
        coordinator.ResetMusicPresentationPreferences();
        editor.SyncPresentation();
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, editor.SpectrumStyle);
        Assert.True(editor.SpectrumLiveAudioCapture);
        Assert.True(editor.IsSpectrumEnabled);

        editor.SpectrumStyle = MusicSpectrumStyles.Auto;
        editor.SpectrumLiveAudioCapture = false;
        SettingsService.ApplyDefaultPreferences(settings.Settings);
        editor.SyncPresentation();
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, editor.SpectrumStyle);
        Assert.True(editor.SpectrumLiveAudioCapture);
    }

    [Fact]
    public async Task Load_LegacySettingsWithoutSpectrumKeys_UsesLiveSilk()
    {
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(Path.Combine(_root, "settings.json"),
            """{"musicDisplayMode":"Cover","musicShowLyrics":false}""");
        var settings = new SettingsService(_root);
        await settings.LoadAsync();
        var snapshot = new FeatureWidgetsSettingsCoordinator(settings).ReadMusicPresentation();
        Assert.Equal(MusicDisplayModes.Cover, snapshot.DisplayMode);
        Assert.False(snapshot.ShowLyrics);
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, snapshot.SpectrumStyle);
        Assert.True(snapshot.SpectrumLiveAudioCapture);
    }

    [Theory]
    [InlineData(MusicSpectrumStyles.Auto)]
    [InlineData(MusicSpectrumStyles.Off)]
    [InlineData(MusicSpectrumStyles.MatrixLed)]
    public async Task Reload_PreservesSavedSpectrumSelectionAndDisabledCapture(string style)
    {
        (SettingsService settings, MusicSettingsViewModel editor) = CreateEditor(_root);
        editor.SpectrumStyle = style;
        editor.SpectrumLiveAudioCapture = false;
        await settings.SaveAsync();

        var reloaded = new SettingsService(_root);
        await reloaded.LoadAsync();
        var snapshot = new FeatureWidgetsSettingsCoordinator(reloaded).ReadMusicPresentation();
        Assert.Equal(style, snapshot.SpectrumStyle);
        Assert.False(snapshot.SpectrumLiveAudioCapture);
    }

    [Fact]
    public void Constructor_ProjectsPersistedPresentationFromTheReadSnapshot()
    {
        (_, MusicSettingsViewModel editor) = CreateEditor(
            _root,
            settings =>
            {
                MusicSettingsSlice music = settings.Settings.Music;
                music.MusicDisplayMode = MusicDisplayModes.Cover;
                music.MusicUseArtworkBackdrop = false;
                music.MusicEnableCoverHoverMotion = false;
                music.MusicHideTimelineWhenUnavailable = false;
                music.MusicShowLyrics = false;
                music.MusicShowCapsuleLyrics = false;
                music.MusicLocalLyricsFolder = @"D:\Music\Lyrics";
            });

        Assert.False(editor.UseArtworkBackdrop);
        Assert.False(editor.EnableCoverHoverMotion);
        Assert.False(editor.HideTimelineWhenUnavailable);
        Assert.False(editor.ShowLyrics);
        Assert.False(editor.ShowCapsuleLyrics);
        Assert.Equal(@"D:\Music\Lyrics", editor.LocalLyricsFolder);
        Assert.True(editor.HasLocalLyricsFolder);
        Assert.Equal(MusicDisplayModes.Cover, editor.DisplayMode);
    }

    [Fact]
    public void ReadSnapshot_NormalizesTheDisplayMode()
    {
        (_, MusicSettingsViewModel editor) = CreateEditor(
            _root,
            settings => settings.Settings.Music.MusicDisplayMode = "Nonsense");

        Assert.Equal(MusicDisplayModes.Auto, editor.DisplayMode);
    }

    [Fact]
    public void UserEdits_WriteThroughTheCoordinatorAndPersist()
    {
        (SettingsService settings, MusicSettingsViewModel editor) = CreateEditor(_root);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        editor.UseArtworkBackdrop = false;
        editor.EnableCoverHoverMotion = false;
        editor.HideTimelineWhenUnavailable = false;
        editor.ShowLyrics = false;
        editor.ShowCapsuleLyrics = false;
        editor.LocalLyricsFolder = @"D:\Music\Lrc";
        editor.DisplayMode = MusicDisplayModes.RecordVertical;

        MusicSettingsSlice music = settings.Settings.Music;
        Assert.False(music.MusicUseArtworkBackdrop);
        Assert.False(music.MusicEnableCoverHoverMotion);
        Assert.False(music.MusicHideTimelineWhenUnavailable);
        Assert.False(music.MusicShowLyrics);
        Assert.False(music.MusicShowCapsuleLyrics);
        Assert.Equal(@"D:\Music\Lrc", music.MusicLocalLyricsFolder);
        Assert.Equal(MusicDisplayModes.RecordVertical, music.MusicDisplayMode);
        Assert.Equal(7, notified);
    }

    [Fact]
    public void ExternalSync_RefreshesTheProjectionWithoutWritingBack()
    {
        (SettingsService settings, MusicSettingsViewModel editor) = CreateEditor(_root);
        int notified = 0;
        settings.SettingsChanged += () => notified++;

        // External mutation (restore, snapshot apply, feature-card reset).
        MusicSettingsSlice music = settings.Settings.Music;
        music.MusicDisplayMode = MusicDisplayModes.Controls;
        music.MusicUseArtworkBackdrop = false;
        music.MusicEnableCoverHoverMotion = false;
        music.MusicHideTimelineWhenUnavailable = false;
        music.MusicShowLyrics = false;
        music.MusicShowCapsuleLyrics = false;
        music.MusicLocalLyricsFolder = @"D:\External\Lyrics";

        int notifiedBeforeSync = notified;
        editor.SyncPresentation();

        Assert.False(editor.UseArtworkBackdrop);
        Assert.False(editor.EnableCoverHoverMotion);
        Assert.False(editor.HideTimelineWhenUnavailable);
        Assert.False(editor.ShowLyrics);
        Assert.False(editor.ShowCapsuleLyrics);
        Assert.Equal(@"D:\External\Lyrics", editor.LocalLyricsFolder);
        Assert.Equal(MusicDisplayModes.Controls, editor.DisplayMode);
        Assert.Equal(notifiedBeforeSync, notified);
    }

    [Fact]
    public void Options_ListCanonicalValuesWithLocalizedNames()
    {
        (_, MusicSettingsViewModel editor) = CreateEditor(_root);

        SettingsOption[] options = [.. editor.AvailableDisplayModeOptions];
        Assert.Equal(5, options.Length);
        Assert.Equal(MusicDisplayModes.Auto, options[0].Value);
        Assert.Equal(MusicDisplayModes.Cover, options[1].Value);
        Assert.Equal(MusicDisplayModes.Controls, options[2].Value);
        Assert.Equal(MusicDisplayModes.RecordVertical, options[3].Value);
        Assert.Equal(MusicDisplayModes.RecordHorizontal, options[4].Value);
        Assert.Equal("Settings.Music.DisplayMode.Auto", options[0].DisplayName);
        Assert.Equal("Settings.Music.DisplayMode.RecordHorizontal", options[4].DisplayName);

        SettingsOption[] spectrumOptions = [.. editor.AvailableSpectrumStyleOptions];
        Assert.Equal(8, spectrumOptions.Length);
        Assert.Equal(MusicSpectrumStyles.Auto, spectrumOptions[0].Value);
        Assert.Equal(MusicSpectrumStyles.SymmetricWave, spectrumOptions[1].Value);
        Assert.Equal(MusicSpectrumStyles.WaveformScrub, spectrumOptions[2].Value);
        Assert.Equal(MusicSpectrumStyles.PeakHoldBars, spectrumOptions[3].Value);
        Assert.Equal(MusicSpectrumStyles.AuroraSilk, spectrumOptions[4].Value);
        Assert.Equal(MusicSpectrumStyles.MatrixLed, spectrumOptions[5].Value);
        Assert.Equal(MusicSpectrumStyles.VinylRadialHalo, spectrumOptions[6].Value);
        Assert.Equal(MusicSpectrumStyles.Off, spectrumOptions[7].Value);
    }

    [Fact]
    public void RefreshLocalization_RebuildsTheOptionsAndNotifies()
    {
        (_, MusicSettingsViewModel editor) = CreateEditor(_root);
        Assert.Equal(
            "Settings.Music.DisplayMode.Cover",
            editor.AvailableDisplayModeOptions[1].DisplayName);

        int notified = 0;
        editor.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(MusicSettingsViewModel.AvailableDisplayModeOptions))
            {
                notified++;
            }
        };
        // A later language switch localizes through the injected delegate.
        var relabeled = new MusicSettingsViewModel(
            new FeatureWidgetsSettingsCoordinator(
                new SettingsService(Path.Combine(_root, "second"))),
            static key => key == "Settings.Music.DisplayMode.Cover" ? "zh:Cover" : key);
        relabeled.RefreshLocalization();
        Assert.Equal("zh:Cover", relabeled.AvailableDisplayModeOptions[1].DisplayName);

        editor.RefreshLocalization();
        Assert.Equal(1, notified);
        // The cache rebuild keeps the canonical values untouched.
        Assert.Equal(MusicDisplayModes.Cover, editor.AvailableDisplayModeOptions[1].Value);
    }

    [Fact]
    public void SettingsService_MusicConstants_AliasTheContractCanonicalValues()
    {
        Assert.Equal(MusicDisplayModes.Auto, SettingsService.MusicDisplayModeAuto);
        Assert.Equal(MusicDisplayModes.Cover, SettingsService.MusicDisplayModeCover);
        Assert.Equal(MusicDisplayModes.Controls, SettingsService.MusicDisplayModeControls);
        Assert.Equal(
            MusicDisplayModes.RecordVertical,
            SettingsService.MusicDisplayModeRecordVertical);
        Assert.Equal(
            MusicDisplayModes.RecordHorizontal,
            SettingsService.MusicDisplayModeRecordHorizontal);
    }

    [Fact]
    public void SettingsShell_NoLongerExposesTheMusicCompatFacade()
    {
        System.Reflection.PropertyInfo[] properties = typeof(ViewModels.SettingsViewModel)
            .GetProperties(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public);
        string[] removed =
        [
            "MusicUseArtworkBackdrop",
            "MusicEnableCoverHoverMotion",
            "SelectedMusicDisplayMode",
            "SelectedMusicDisplayModeText",
            "AvailableMusicDisplayModeOptions"
        ];
        foreach (string name in removed)
        {
            Assert.DoesNotContain(properties, property => property.Name == name);
        }
    }

    [Fact]
    public void AutoDetectLocalLyricsFolders_AppendsDeduplicated_FormatsLocalizedStatus_AndClearsOnEmpty()
    {
        bool useEnglish = false;
        string Localize(string key) => (useEnglish, key) switch
        {
            (false, "Settings.Music.LocalLyricsFolder.AutoDetect.Found") => "已识别并填入：{0}",
            (false, "Settings.Music.LocalLyricsFolder.Player.QqMusic") => "QQ音乐",
            (false, "Settings.Music.LocalLyricsFolder.Player.KuGou") => "酷狗音乐",
            (false, "Settings.Music.LocalLyricsFolder.Player.NetEase") => "网易云音乐",
            (true, "Settings.Music.LocalLyricsFolder.AutoDetect.Found") => "Detected and added: {0}",
            (true, "Settings.Music.LocalLyricsFolder.Player.QqMusic") => "QQ Music",
            (true, "Settings.Music.LocalLyricsFolder.Player.KuGou") => "KuGou Music",
            (true, "Settings.Music.LocalLyricsFolder.Player.NetEase") => "NetEase Cloud Music",
            (_, "Settings.Music.LocalLyricsFolder.AutoDetect.None") => "未检测到默认目录",
            _ => key
        };

        var settings = new SettingsService(_root);
        var coordinator = new FeatureWidgetsSettingsCoordinator(settings);
        var editor = new MusicSettingsViewModel(coordinator, Localize)
        {
            LocalLyricsFolder = @"D:\MyCustomLrc"
        };

        DetectedPlayerLyricsCache[] stubDetected =
        [
            new(DetectedLyricsPlayerKind.QqMusic, @"F:\QQMusicCache\QQMusicLyricNew"),
            new(DetectedLyricsPlayerKind.KuGouMusic, @"F:\KuGou\Lyric"),
            new(DetectedLyricsPlayerKind.NetEaseCloudMusic, @"C:\Users\demo\AppData\Local\NetEase\CloudMusic\Cache")
        ];

        int count = editor.AutoDetectLocalLyricsFolders(() => stubDetected);
        Assert.Equal(3, count);
        Assert.Equal(
            @"D:\MyCustomLrc;F:\QQMusicCache\QQMusicLyricNew;F:\KuGou\Lyric;C:\Users\demo\AppData\Local\NetEase\CloudMusic\Cache",
            editor.LocalLyricsFolder);
        Assert.Equal(editor.LocalLyricsFolder, settings.Settings.Music.MusicLocalLyricsFolder);
        Assert.True(editor.HasAutoDetectStatusText);
        Assert.Equal("已识别并填入：QQ音乐 / 酷狗音乐 / 网易云音乐", editor.AutoDetectStatusText);

        // Re-running auto-detect does not duplicate already-configured folders.
        _ = editor.AutoDetectLocalLyricsFolders(() => stubDetected);
        Assert.Equal(
            @"D:\MyCustomLrc;F:\QQMusicCache\QQMusicLyricNew;F:\KuGou\Lyric;C:\Users\demo\AppData\Local\NetEase\CloudMusic\Cache",
            editor.LocalLyricsFolder);

        // Language switch re-localizes the status text in place.
        useEnglish = true;
        editor.RefreshLocalization();
        Assert.Equal(
            "Detected and added: QQ Music / KuGou Music / NetEase Cloud Music",
            editor.AutoDetectStatusText);

        // Clearing the folder clears the auto-detect status line.
        editor.LocalLyricsFolder = string.Empty;
        Assert.False(editor.HasAutoDetectStatusText);
        Assert.Equal(string.Empty, editor.AutoDetectStatusText);

        // Empty detection shows localized fallback guidance.
        int noneCount = editor.AutoDetectLocalLyricsFolders(static () => []);
        Assert.Equal(0, noneCount);
        Assert.True(editor.HasAutoDetectStatusText);
        Assert.Equal("未检测到默认目录", editor.AutoDetectStatusText);
    }

}
