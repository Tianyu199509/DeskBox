using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Features.Music;

/// <summary>
/// Music-section settings editor. Owns the section's XAML binding surface
/// (display mode combo, presentation toggles, and synchronized lyrics options): reads project
/// through the read snapshot of <see cref="IFeatureWidgetsSettings"/>, user
/// edits write through the same coordinator ports the legacy shell used,
/// and external refresh paths (settings broadcasts, feature-card default
/// restores, language changes) re-sync the projection instead of writing
/// back. The bindable property names intentionally drop the legacy
/// <c>Music</c> prefix: the section-level DataContext switch means they no
/// longer need to be unique across the whole shell, and unprefixed names
/// keep the flat <c>AppSettings</c> facade-name ratchet shrinking. Like the
/// Todo editor, this class references neither App nor WinUI nor the
/// settings adapter; localization arrives as a delegate.
/// </summary>
public sealed partial class MusicSettingsViewModel : ObservableObject
{
    private static readonly string[] DisplayModes =
    [
        MusicDisplayModes.Auto,
        MusicDisplayModes.Cover,
        MusicDisplayModes.Controls,
        MusicDisplayModes.RecordVertical,
        MusicDisplayModes.RecordHorizontal
    ];

    private static readonly string[] DisplayModeNameKeys =
    [
        "Settings.Music.DisplayMode.Auto",
        "Settings.Music.DisplayMode.Cover",
        "Settings.Music.DisplayMode.Controls",
        "Settings.Music.DisplayMode.RecordVertical",
        "Settings.Music.DisplayMode.RecordHorizontal"
    ];

    private static readonly string[] SpectrumStyles =
    [
        MusicSpectrumStyles.Auto,
        MusicSpectrumStyles.SymmetricWave,
        MusicSpectrumStyles.WaveformScrub,
        MusicSpectrumStyles.PeakHoldBars,
        MusicSpectrumStyles.AuroraSilk,
        MusicSpectrumStyles.MatrixLed,
        MusicSpectrumStyles.VinylRadialHalo,
        MusicSpectrumStyles.Off
    ];

    private static readonly string[] SpectrumStyleNameKeys =
    [
        "Settings.Music.SpectrumStyle.Auto",
        "Settings.Music.SpectrumStyle.SymmetricWave",
        "Settings.Music.SpectrumStyle.WaveformScrub",
        "Settings.Music.SpectrumStyle.PeakHoldBars",
        "Settings.Music.SpectrumStyle.AuroraSilk",
        "Settings.Music.SpectrumStyle.MatrixLed",
        "Settings.Music.SpectrumStyle.VinylRadialHalo",
        "Settings.Music.SpectrumStyle.Off"
    ];

    private readonly IFeatureWidgetsSettings _settings;
    private readonly Func<string, string> _localize;
    private readonly Func<IReadOnlyList<DetectedPlayerLyricsCache>>? _detectLocalLyricsCaches;
    private bool _isSyncingPresentation;
    private string _spectrumIntensity = "Standard";
    private string _sourceMode = MusicSourceModes.Smart;
    private string _pinnedSource = "";
    private LyricsLocations _locations = new("", "", "");

    public IReadOnlyList<SettingsOption> IntensityOptions => new SettingsOption[]
    {
        new("Soft", _localize("Music.Intensity.Soft")),
        new("Standard", _localize("Music.Intensity.Standard")),
        new("Strong", _localize("Music.Intensity.Strong"))
    };

    public string SpectrumIntensity
    {
        get => _spectrumIntensity;
        set
        {
            if (value is "Soft" or "Standard" or "Strong" &&
                SetProperty(ref _spectrumIntensity, value) && !_isSyncingPresentation)
                _settings.SetMusicSpectrumIntensity(value);
        }
    }

    public IReadOnlyList<SettingsOption> SourceOptions
    {
        get
        {
            var options = new List<SettingsOption>
            {
                new(MusicSourceModes.Smart, _localize("Music.SmartSource")),
                new(MusicSourceModes.System, _localize("Music.FollowSystemSource"))
            };
            if (_pinnedSource.Length > 0)
                options.Add(new(MusicSourceModes.Pinned, _localize("Music.PinnedSource") + " · " +
                    MusicPlayerCatalog.DisplayName(_pinnedSource)));
            return options.ToArray();
        }
    }

    public string SourceMode
    {
        get => _sourceMode;
        set
        {
            if (value is not (MusicSourceModes.Smart or MusicSourceModes.System or MusicSourceModes.Pinned)) return;
            if (SetProperty(ref _sourceMode, value) && !_isSyncingPresentation)
                _settings.SetMusicSource(value, _pinnedSource);
        }
    }

    public LyricsLocations Locations => _locations;

    public void AddManualFolder(string path) => SaveLocations(_locations.AddManual(path));
    public void RemoveFolder(string path) => SaveLocations(_locations.Remove(path));

    public void ClearFolders()
    {
        var next = _locations;
        foreach (var path in LocalLyricsFolderList.Split(next.All)) next = next.Remove(path);
        SaveLocations(next);
        ClearAutoDetectStatus();
    }

    private void SaveLocations(LyricsLocations next)
    {
        if (next == _locations) return;
        _locations = next;
        _settings.SetMusicLyricsLocations(next);
        SyncPresentation();
        ClearAutoDetectStatus();
    }

    public async Task RescanAsync(Func<bool> canApply)
    {
        var original = _locations;
        var found = await Task.Run(() => _detectLocalLyricsCaches?.Invoke() ?? Array.Empty<DetectedPlayerLyricsCache>());
        if (canApply() && _locations == original) AutoDetectLocalLyricsFolders(() => found);
    }

    private string[]? _cachedDisplayModeNames;
    private string[]? _cachedSpectrumStyleNames;
    private string _displayMode = MusicDisplayModes.Auto;
    private string _spectrumStyle = MusicSettingsSlice.DefaultSpectrumStyle;
    private DetectedLyricsPlayerKind[]? _lastAutoDetectedPlayers;
    private bool _lastAutoDetectFoundNone;

    public MusicSettingsViewModel(
        IFeatureWidgetsSettings settings,
        Func<string, string> localize,
        Func<IReadOnlyList<DetectedPlayerLyricsCache>>? detectLocalLyricsCaches = null)
    {
        _settings = settings;
        _localize = localize;
        _detectLocalLyricsCaches = detectLocalLyricsCaches;
        SyncPresentation();
    }

    [ObservableProperty]
    public partial bool UseArtworkBackdrop { get; set; } = true;

    partial void OnUseArtworkBackdropChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicUseArtworkBackdrop(value);
        }
    }

    [ObservableProperty]
    public partial bool EnableCoverHoverMotion { get; set; } = true;

    partial void OnEnableCoverHoverMotionChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicEnableCoverHoverMotion(value);
        }
    }

    [ObservableProperty]
    public partial bool HideTimelineWhenUnavailable { get; set; } = true;

    partial void OnHideTimelineWhenUnavailableChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicHideTimelineWhenUnavailable(value);
        }
    }

    [ObservableProperty]
    public partial bool ShowLyrics { get; set; } = true;

    partial void OnShowLyricsChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicShowLyrics(value);
        }
    }

    [ObservableProperty]
    public partial bool ShowCapsuleLyrics { get; set; } = true;

    partial void OnShowCapsuleLyricsChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicShowCapsuleLyrics(value);
        }
    }

    [ObservableProperty]
    public partial string LocalLyricsFolder { get; set; } = string.Empty;

    partial void OnLocalLyricsFolderChanged(string value)
    {
        if (!_isSyncingPresentation)
        {
            _locations = new(value, "", _locations.Ignored);
            _settings.SetMusicLyricsLocations(_locations);
            OnPropertyChanged(nameof(Locations));
            if (string.IsNullOrWhiteSpace(value))
            {
                ClearAutoDetectStatus();
            }
        }

        OnPropertyChanged(nameof(HasLocalLyricsFolder));
        OnPropertyChanged(nameof(LocalLyricsFolderDisplayText));
    }

    public bool HasLocalLyricsFolder => !string.IsNullOrWhiteSpace(LocalLyricsFolder);

    public string LocalLyricsFolderDisplayText => HasLocalLyricsFolder
        ? LocalLyricsFolder
        : _localize("Settings.Music.LocalLyricsFolder.Unset");

    [ObservableProperty]
    public partial string AutoDetectStatusText { get; set; } = string.Empty;

    partial void OnAutoDetectStatusTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasAutoDetectStatusText));
    }

    public bool HasAutoDetectStatusText => !string.IsNullOrWhiteSpace(AutoDetectStatusText);

    public int AutoDetectLocalLyricsFolders(
        Func<IReadOnlyList<DetectedPlayerLyricsCache>>? detector = null)
    {
        IReadOnlyList<DetectedPlayerLyricsCache> detected =
            detector?.Invoke() ?? _detectLocalLyricsCaches?.Invoke() ?? [];
        if (detected.Count == 0)
        {
            _lastAutoDetectedPlayers = null;
            _lastAutoDetectFoundNone = true;
            AutoDetectStatusText = _localize("Settings.Music.LocalLyricsFolder.AutoDetect.None");
            return 0;
        }

        var distinctPlayers = new List<DetectedLyricsPlayerKind>(3);
        for (int i = 0; i < detected.Count; i++)
        {
            if (!distinctPlayers.Contains(detected[i].Player))
            {
                distinctPlayers.Add(detected[i].Player);
            }
        }

        SaveLocations(_locations.Reconcile(detected, explicitRescan: true));
        _lastAutoDetectedPlayers = distinctPlayers.ToArray();
        _lastAutoDetectFoundNone = false;
        AutoDetectStatusText = FormatDetectedPlayersStatus(_lastAutoDetectedPlayers);
        return detected.Count;
    }

    public void ClearAutoDetectStatus()
    {
        _lastAutoDetectedPlayers = null;
        _lastAutoDetectFoundNone = false;
        AutoDetectStatusText = string.Empty;
    }

    private string FormatDetectedPlayersStatus(DetectedLyricsPlayerKind[] players)
    {
        var names = new string[players.Length];
        for (int i = 0; i < players.Length; i++)
        {
            string key = players[i] switch
            {
                DetectedLyricsPlayerKind.QqMusic => "Settings.Music.LocalLyricsFolder.Player.QqMusic",
                DetectedLyricsPlayerKind.KuGouMusic => "Settings.Music.LocalLyricsFolder.Player.KuGou",
                DetectedLyricsPlayerKind.NetEaseCloudMusic => "Settings.Music.LocalLyricsFolder.Player.NetEase",
                DetectedLyricsPlayerKind.LocalPlayer => "Settings.Music.LocalLyricsFolder.Title",
                _ => ""
            };
            names[i] = key.Length > 0 ? _localize(key) : players[i] switch
            {
                DetectedLyricsPlayerKind.Foobar2000 => "foobar2000",
                DetectedLyricsPlayerKind.MusicBee => "MusicBee",
                _ => "AIMP"
            };
        }

        string joined = string.Join(" / ", names);
        string template = _localize("Settings.Music.LocalLyricsFolder.AutoDetect.Found");
        return template.Contains("{0}", StringComparison.Ordinal)
            ? string.Format(CultureInfo.CurrentCulture, template, joined)
            : $"{template} {joined}";
    }

    public string DisplayMode
    {
        get => _displayMode;
        set
        {
            // The combo only offers canonical values and the coordinator
            // normalizes writes, so the editor stores the raw selection and
            // re-syncs from the normalized snapshot on the next broadcast.
            if (!SetProperty(ref _displayMode, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetMusicDisplayMode(value);
            }
        }
    }

    public IReadOnlyList<SettingsOption> AvailableDisplayModeOptions
    {
        get
        {
            // Build a real SettingsOption[] (not a collection expression): the
            // hidden read-only-array type cannot marshal across the WinRT ABI
            // in Native AOT builds and would leave the ItemsSource empty.
            _cachedDisplayModeNames ??= DisplayModeNameKeys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[DisplayModes.Length];
            for (int index = 0; index < DisplayModes.Length; index++)
            {
                options[index] = new SettingsOption(DisplayModes[index], _cachedDisplayModeNames[index]);
            }

            return options;
        }
    }

    public string SpectrumStyle
    {
        get => _spectrumStyle;
        set
        {
            if (!SetProperty(ref _spectrumStyle, value))
            {
                return;
            }

            if (!_isSyncingPresentation)
            {
                _settings.SetMusicSpectrumStyle(value);
            }

            OnPropertyChanged(nameof(IsSpectrumEnabled));
        }
    }

    public bool IsSpectrumEnabled =>
        !string.Equals(SpectrumStyle, MusicSpectrumStyles.Off, StringComparison.Ordinal);

    [ObservableProperty]
    public partial bool SpectrumLiveAudioCapture { get; set; } = MusicSettingsSlice.DefaultSpectrumLiveAudioCapture;

    partial void OnSpectrumLiveAudioCaptureChanged(bool value)
    {
        if (!_isSyncingPresentation)
        {
            _settings.SetMusicSpectrumLiveAudioCapture(value);
        }
    }

    public IReadOnlyList<SettingsOption> AvailableSpectrumStyleOptions
    {
        get
        {
            _cachedSpectrumStyleNames ??= SpectrumStyleNameKeys.Select(key => _localize(key)).ToArray();
            var options = new SettingsOption[SpectrumStyles.Length];
            for (int index = 0; index < SpectrumStyles.Length; index++)
            {
                options[index] = new SettingsOption(SpectrumStyles[index], _cachedSpectrumStyleNames[index]);
            }

            return options;
        }
    }

    /// <summary>
    /// Re-projects the persisted music presentation state onto the binding
    /// surface without writing back. Called on construction, settings
    /// broadcasts and feature-card default restores.
    /// </summary>
    public void SyncPresentation()
    {
        MusicPresentationSettings snapshot = _settings.ReadMusicPresentation();
        _isSyncingPresentation = true;
        try
        {
            UseArtworkBackdrop = snapshot.UseArtworkBackdrop;
            EnableCoverHoverMotion = snapshot.EnableCoverHoverMotion;
            DisplayMode = snapshot.DisplayMode;
            SpectrumIntensity = snapshot.SpectrumIntensity;
            if (_pinnedSource != snapshot.PinnedSourceAppId)
            {
                _pinnedSource = snapshot.PinnedSourceAppId;
                OnPropertyChanged(nameof(SourceOptions));
            }
            SourceMode = snapshot.SourceMode;
            SpectrumStyle = snapshot.SpectrumStyle;
            SpectrumLiveAudioCapture = snapshot.SpectrumLiveAudioCapture;
            HideTimelineWhenUnavailable = snapshot.HideTimelineWhenUnavailable;
            ShowLyrics = snapshot.ShowLyrics;
            ShowCapsuleLyrics = snapshot.ShowCapsuleLyrics;
            var next = new LyricsLocations(snapshot.LocalLyricsFolder ?? "", snapshot.AutoLyricsFolders, snapshot.IgnoredLyricsFolders);
            if (_locations != next || LocalLyricsFolder != next.All)
            {
                _locations = next;
                LocalLyricsFolder = next.All;
                ClearAutoDetectStatus();
                OnPropertyChanged(nameof(Locations));
            }
        }
        finally
        {
            _isSyncingPresentation = false;
        }

        OnPropertyChanged(nameof(HasLocalLyricsFolder));
        OnPropertyChanged(nameof(LocalLyricsFolderDisplayText));
        OnPropertyChanged(nameof(IsSpectrumEnabled));
        if (!HasLocalLyricsFolder && _lastAutoDetectedPlayers is not null)
        {
            ClearAutoDetectStatus();
        }
    }

    /// <summary>
    /// Drops the localized display-name cache after a language change so the
    /// options list re-projects in the new language.
    /// </summary>
    public void RefreshLocalization()
    {
        _cachedDisplayModeNames = null;
        _cachedSpectrumStyleNames = null;
        string prevDisplayMode = DisplayMode;
        string prevSpectrumStyle = SpectrumStyle;
        _isSyncingPresentation = true;
        try
        {
            OnPropertyChanged(nameof(IntensityOptions));
            OnPropertyChanged(nameof(SourceOptions));
            OnPropertyChanged(nameof(SpectrumIntensity));
            OnPropertyChanged(nameof(SourceMode));
            OnPropertyChanged(nameof(Locations));
            OnPropertyChanged(nameof(AvailableDisplayModeOptions));
            OnPropertyChanged(nameof(AvailableSpectrumStyleOptions));
            DisplayMode = prevDisplayMode;
            SpectrumStyle = prevSpectrumStyle;
            OnPropertyChanged(nameof(DisplayMode));
            OnPropertyChanged(nameof(SpectrumStyle));
            OnPropertyChanged(nameof(IsSpectrumEnabled));
        }
        finally
        {
            _isSyncingPresentation = false;
        }

        OnPropertyChanged(nameof(LocalLyricsFolderDisplayText));
        if (_lastAutoDetectedPlayers is { Length: > 0 })
        {
            AutoDetectStatusText = FormatDetectedPlayersStatus(_lastAutoDetectedPlayers);
        }
        else if (_lastAutoDetectFoundNone)
        {
            AutoDetectStatusText = _localize("Settings.Music.LocalLyricsFolder.AutoDetect.None");
        }
    }
}
