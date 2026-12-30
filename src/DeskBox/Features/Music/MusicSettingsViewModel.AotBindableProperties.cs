#if DESKBOX_NATIVE_AOT
namespace DeskBox.Features.Music;

// The music settings section keeps its runtime {Binding} surface and binds
// through a section-level DataContext switch. Expose only the properties
// used by that XAML surface in NativeAOT builds, mirroring the
// GlanceWidgetViewModel bridge pattern.
[WinRT.GeneratedBindableCustomProperty([
    nameof(AutoDetectStatusText),
    nameof(AvailableDisplayModeOptions),
    nameof(AvailableSpectrumStyleOptions),
    nameof(DisplayMode),
    nameof(EnableCoverHoverMotion),
    nameof(HasAutoDetectStatusText),
    nameof(HasLocalLyricsFolder),
    nameof(HideTimelineWhenUnavailable),
    nameof(IsSpectrumEnabled),
    nameof(LocalLyricsFolder),
    nameof(LocalLyricsFolderDisplayText),
    nameof(ShowCapsuleLyrics),
    nameof(ShowLyrics),
    nameof(SpectrumLiveAudioCapture),
    nameof(SpectrumStyle),
    nameof(IntensityOptions),
    nameof(SpectrumIntensity),
    nameof(SourceOptions),
    nameof(SourceMode),
    nameof(UseArtworkBackdrop)
], [])]
public sealed partial class MusicSettingsViewModel
{
}
#endif
