namespace DeskBox.Models;

/// <summary>
/// Music widget presentation preferences.
/// </summary>
public sealed class MusicSettingsSlice
{
    public const string DefaultSpectrumStyle = Contracts.MusicSpectrumStyles.AuroraSilk;
    public const bool DefaultSpectrumLiveAudioCapture = true;

    public string MusicSpectrumIntensity { get; set; } = "Standard";
    public string MusicSourceMode { get; set; } = "Smart";
    public string MusicPinnedSourceAppId { get; set; } = "";
    public string MusicAutoLyricsFolders { get; set; } = "";
    public string MusicIgnoredLyricsFolders { get; set; } = "";

    internal Contracts.LyricsLocations Locations() => new(MusicLocalLyricsFolder ?? "",
        MusicAutoLyricsFolders ?? "", MusicIgnoredLyricsFolders ?? "");

    internal void ApplyLocations(Contracts.LyricsLocations locations)
    {
        MusicLocalLyricsFolder = locations.All;
        MusicAutoLyricsFolders = locations.Automatic;
        MusicIgnoredLyricsFolders = locations.Ignored;
    }

    public void ResetPlaybackPreferences()
    {
        MusicSpectrumStyle = DefaultSpectrumStyle;
        MusicSpectrumLiveAudioCapture = DefaultSpectrumLiveAudioCapture;
        MusicSpectrumIntensity = "Standard";
        MusicSourceMode = "Smart";
        MusicPinnedSourceAppId = string.Empty;
    }

    internal bool NormalizePlaybackPreferences()
    {
        string intensity = MusicSpectrumIntensity is "Soft" or "Strong" ? MusicSpectrumIntensity : "Standard";
        string pinned = MusicPinnedSourceAppId is { Length: <= 1024 } ? MusicPinnedSourceAppId.Trim() : "";
        string mode = MusicSourceMode == "Pinned" && pinned.Length > 0 ? "Pinned" :
            MusicSourceMode == "System" ? "System" : "Smart";
        if (mode != "Pinned") pinned = "";
        bool changed = MusicSourceMode != mode || MusicPinnedSourceAppId != pinned ||
            MusicSpectrumIntensity != intensity || MusicLocalLyricsFolder is null ||
            MusicAutoLyricsFolders is null || MusicIgnoredLyricsFolders is null;
        MusicSourceMode = mode;
        MusicPinnedSourceAppId = pinned;
        MusicSpectrumIntensity = intensity;
        MusicLocalLyricsFolder ??= "";
        MusicAutoLyricsFolders ??= "";
        MusicIgnoredLyricsFolders ??= "";
        return changed;
    }

    /// <summary>Whether the Music widget uses album artwork color as a soft backdrop.</summary>
    public bool MusicUseArtworkBackdrop { get; set; } = true;

    /// <summary>Whether the Music widget album cover reacts lightly to pointer hover.</summary>
    public bool MusicEnableCoverHoverMotion { get; set; } = true;

    /// <summary>
    /// Music widget layout mode. Valid values: <c>"Auto"</c>, <c>"Cover"</c>, <c>"Controls"</c>.
    /// </summary>
    public string MusicDisplayMode { get; set; } = "Auto";

    /// <summary>
    /// Whether the progress bar and time labels collapse when the player
    /// publishes no timeline (position and duration) through SMTC.
    /// </summary>
    public bool MusicHideTimelineWhenUnavailable { get; set; } = true;

    /// <summary>Whether synchronized lyrics are matched and displayed in the Music widget.</summary>
    public bool MusicShowLyrics { get; set; } = true;

    /// <summary>Whether the active lyric line is shown as the subtitle when collapsed into a capsule.</summary>
    public bool MusicShowCapsuleLyrics { get; set; } = true;

    /// <summary>Local lyric folders, including user selections and detected player caches.</summary>
    public string MusicLocalLyricsFolder { get; set; } = string.Empty;

    /// <summary>
    /// Music widget audio spectrum visual style. Valid values: <c>"Auto"</c>, <c>"Off"</c>,
    /// <c>"SymmetricWave"</c>, <c>"WaveformScrub"</c>, <c>"PeakHoldBars"</c>,
    /// <c>"AuroraSilk"</c>, <c>"MatrixLed"</c>, <c>"VinylRadialHalo"</c>.
    /// </summary>
    public string MusicSpectrumStyle { get; set; } = DefaultSpectrumStyle;

    /// <summary>
    /// Whether the Music widget captures live system playback audio via WASAPI Loopback
    /// to drive a visible, playing spectrum. Disabling capture selects synthesized motion.
    /// </summary>
    public bool MusicSpectrumLiveAudioCapture { get; set; } = DefaultSpectrumLiveAudioCapture;
}
