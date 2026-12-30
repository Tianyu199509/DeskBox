using System.Text.Json.Serialization;

namespace DeskBox.Models;

/// <summary>
/// Root settings object that is serialized to/from the JSON config file.
/// State lives in per-domain <c>*SettingsSlice</c> objects; the flat
/// properties below are the serialization facade and the legacy access
/// surface. Declaration order here defines the on-disk member order.
/// </summary>
/// <remarks>
/// Batch 51 adjudication (schema-equivalent narrowing): the 220 passthrough
/// properties below are the frozen settings.json wire contract, not removable
/// facade weight. Serializing slice members directly was evaluated and
/// rejected — the flat member order interleaves all 13 slices, and the one
/// legacy wire-attribute pair (<see cref="LegacyWidgetCapsuleModeEnabled"/>
/// JsonPropertyName + WhenWritingNull) lives here — so no byte-equivalent
/// path removes these properties. Adding or removing a passthrough is a
/// disk-schema change and requires a schema-versioned migration; runtime code
/// reads the slices (<c>Settings.&lt;Slice&gt;.&lt;Prop&gt;</c>) and the
/// SettingsSliceOwnershipContractTests access ratchet keeps facade references
/// shrinking toward that end state.
/// </remarks>
public sealed class AppSettings
{
    /// <summary>
    /// Settings schema version for migration purposes.
    /// New or legacy settings without this field begin at version 1 and are
    /// advanced by <see cref="DeskBox.Services.SettingsMigrationPipeline"/>.
    /// </summary>
    public int SchemaVersion { get; set; } = 1;

    // ─── Ownership slices (never serialized directly) ───────────────

    [JsonIgnore]
    public CoreSettingsSlice Core { get; } = new();

    [JsonIgnore]
    public PerformanceSettingsSlice Performance { get; } = new();

    [JsonIgnore]
    public QuickCaptureSettingsSlice QuickCapture { get; } = new();

    [JsonIgnore]
    public TodoSettingsSlice Todo { get; } = new();

    [JsonIgnore]
    public MusicSettingsSlice Music { get; } = new();

    [JsonIgnore]
    public WidgetShellSettingsSlice WidgetShell { get; } = new();

    [JsonIgnore]
    public FileWidgetSettingsSlice FileWidget { get; } = new();

    [JsonIgnore]
    public BackupSettingsSlice Backup { get; } = new();

    [JsonIgnore]
    public CloudBackupSettingsSlice CloudBackup { get; } = new();

    [JsonIgnore]
    public DesktopOrganizationSettingsSlice DesktopOrganization { get; } = new();

    [JsonIgnore]
    public WidgetLayoutSettingsSlice WidgetLayout { get; } = new();

    [JsonIgnore]
    public WeatherSettingsSlice Weather { get; } = new();

    [JsonIgnore]
    public SearchSettingsSlice Search { get; } = new();

    [JsonIgnore]
    public ClipboardSettingsSlice Clipboard { get; } = new();

    // ─── Serialization facade (wire contract, order-significant) ──

    /// <inheritdoc cref="CoreSettingsSlice.Theme"/>
    public string Theme { get => Core.Theme; set => Core.Theme = value; }

    /// <inheritdoc cref="CoreSettingsSlice.TrayIconStyle"/>
    public string TrayIconStyle { get => Core.TrayIconStyle; set => Core.TrayIconStyle = value; }

    /// <inheritdoc cref="CoreSettingsSlice.Language"/>
    public string Language { get => Core.Language; set => Core.Language = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AccentColorMode"/>
    public string AccentColorMode { get => Core.AccentColorMode; set => Core.AccentColorMode = value; }

    /// <inheritdoc cref="CoreSettingsSlice.CustomAccentColor"/>
    public string CustomAccentColor { get => Core.CustomAccentColor; set => Core.CustomAccentColor = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AutoStart"/>
    public bool AutoStart { get => Core.AutoStart; set => Core.AutoStart = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AutoStartDefaultApplied"/>
    public bool AutoStartDefaultApplied { get => Core.AutoStartDefaultApplied; set => Core.AutoStartDefaultApplied = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AutoStartMode"/>
    public StartupMode? AutoStartMode { get => Core.AutoStartMode; set => Core.AutoStartMode = value; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public StartupPreference AutoStartPreference { get => Core.AutoStartPreference; set => Core.AutoStartPreference = value; }

    /// <inheritdoc cref="CoreSettingsSlice.SilentStartup"/>
    public bool SilentStartup { get => Core.SilentStartup; set => Core.SilentStartup = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.PerformanceMode"/>
    public string PerformanceMode { get => Performance.PerformanceMode; set => Performance.PerformanceMode = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.HiddenCacheCleanupDelaySeconds"/>
    public int HiddenCacheCleanupDelaySeconds { get => Performance.HiddenCacheCleanupDelaySeconds; set => Performance.HiddenCacheCleanupDelaySeconds = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.HiddenCacheCleanupScope"/>
    public string HiddenCacheCleanupScope { get => Performance.HiddenCacheCleanupScope; set => Performance.HiddenCacheCleanupScope = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.VisibleIdleCacheCleanupDelaySeconds"/>
    public int VisibleIdleCacheCleanupDelaySeconds { get => Performance.VisibleIdleCacheCleanupDelaySeconds; set => Performance.VisibleIdleCacheCleanupDelaySeconds = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.IdleWorkingSetTrimEnabled"/>
    public bool IdleWorkingSetTrimEnabled { get => Performance.IdleWorkingSetTrimEnabled; set => Performance.IdleWorkingSetTrimEnabled = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.IdleWorkingSetTrimDelaySeconds"/>
    public int IdleWorkingSetTrimDelaySeconds { get => Performance.IdleWorkingSetTrimDelaySeconds; set => Performance.IdleWorkingSetTrimDelaySeconds = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.ImmediateHiddenWorkingSetTrimEnabled"/>
    public bool ImmediateHiddenWorkingSetTrimEnabled { get => Performance.ImmediateHiddenWorkingSetTrimEnabled; set => Performance.ImmediateHiddenWorkingSetTrimEnabled = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.QuiescenceWorkingSetTrimEnabled"/>
    public bool QuiescenceWorkingSetTrimEnabled { get => Performance.QuiescenceWorkingSetTrimEnabled; set => Performance.QuiescenceWorkingSetTrimEnabled = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.TransientWindowReleaseDelaySeconds"/>
    public int TransientWindowReleaseDelaySeconds { get => Performance.TransientWindowReleaseDelaySeconds; set => Performance.TransientWindowReleaseDelaySeconds = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.PerformanceCacheBudget"/>
    public string PerformanceCacheBudget { get => Performance.PerformanceCacheBudget; set => Performance.PerformanceCacheBudget = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.EnableContinuousDecorativeAnimations"/>
    public bool EnableContinuousDecorativeAnimations { get => Performance.EnableContinuousDecorativeAnimations; set => Performance.EnableContinuousDecorativeAnimations = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.EnableTextMarqueeAnimations"/>
    public bool EnableTextMarqueeAnimations { get => Performance.EnableTextMarqueeAnimations; set => Performance.EnableTextMarqueeAnimations = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.EnableVinylRotationAnimations"/>
    public bool EnableVinylRotationAnimations { get => Performance.EnableVinylRotationAnimations; set => Performance.EnableVinylRotationAnimations = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.EnableGlanceImageAutoRotation"/>
    public bool EnableGlanceImageAutoRotation { get => Performance.EnableGlanceImageAutoRotation; set => Performance.EnableGlanceImageAutoRotation = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.EnableCompactAmbientAnimations"/>
    public bool EnableCompactAmbientAnimations { get => Performance.EnableCompactAmbientAnimations; set => Performance.EnableCompactAmbientAnimations = value; }

    /// <inheritdoc cref="PerformanceSettingsSlice.KeepCapsuleContentWarm"/>
    public bool KeepCapsuleContentWarm { get => Performance.KeepCapsuleContentWarm; set => Performance.KeepCapsuleContentWarm = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AutoCheckForUpdates"/>
    public bool AutoCheckForUpdates { get => Core.AutoCheckForUpdates; set => Core.AutoCheckForUpdates = value; }

    /// <inheritdoc cref="CoreSettingsSlice.LastUpdateCheckAt"/>
    public DateTimeOffset? LastUpdateCheckAt { get => Core.LastUpdateCheckAt; set => Core.LastUpdateCheckAt = value; }

    /// <inheritdoc cref="CoreSettingsSlice.ShowReleaseNotesAfterUpdate"/>
    public bool ShowReleaseNotesAfterUpdate { get => Core.ShowReleaseNotesAfterUpdate; set => Core.ShowReleaseNotesAfterUpdate = value; }

    /// <inheritdoc cref="CoreSettingsSlice.LastRunVersion"/>
    public string? LastRunVersion { get => Core.LastRunVersion; set => Core.LastRunVersion = value; }

    /// <inheritdoc cref="CoreSettingsSlice.AutoDownloadUpdates"/>
    public bool AutoDownloadUpdates { get => Core.AutoDownloadUpdates; set => Core.AutoDownloadUpdates = value; }
    public bool AutoSwitchUpdateRoute { get => Core.AutoSwitchUpdateRoute; set => Core.AutoSwitchUpdateRoute = value; }

    /// <inheritdoc cref="CoreSettingsSlice.ShowUpdateToastNotification"/>
    public bool ShowUpdateToastNotification { get => Core.ShowUpdateToastNotification; set => Core.ShowUpdateToastNotification = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureEnabled"/>
    public bool QuickCaptureEnabled { get => QuickCapture.QuickCaptureEnabled; set => QuickCapture.QuickCaptureEnabled = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoEnabled"/>
    public bool TodoEnabled { get => Todo.TodoEnabled; set => Todo.TodoEnabled = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.FeatureWidgetEnabledStates"/>
    public Dictionary<string, bool> FeatureWidgetEnabledStates { get => WidgetLayout.FeatureWidgetEnabledStates; set => WidgetLayout.FeatureWidgetEnabledStates = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureClipboardEnabled"/>
    public bool QuickCaptureClipboardEnabled { get => QuickCapture.QuickCaptureClipboardEnabled; set => QuickCapture.QuickCaptureClipboardEnabled = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureImageClipboardEnabled"/>
    public bool QuickCaptureImageClipboardEnabled { get => QuickCapture.QuickCaptureImageClipboardEnabled; set => QuickCapture.QuickCaptureImageClipboardEnabled = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureRecentLimit"/>
    public int QuickCaptureRecentLimit { get => QuickCapture.QuickCaptureRecentLimit; set => QuickCapture.QuickCaptureRecentLimit = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureShowCreatedTime"/>
    public bool QuickCaptureShowCreatedTime { get => QuickCapture.QuickCaptureShowCreatedTime; set => QuickCapture.QuickCaptureShowCreatedTime = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureItemPreviewLineCount"/>
    public int QuickCaptureItemPreviewLineCount { get => QuickCapture.QuickCaptureItemPreviewLineCount; set => QuickCapture.QuickCaptureItemPreviewLineCount = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureListTextSize"/>
    public double QuickCaptureListTextSize { get => QuickCapture.QuickCaptureListTextSize; set => QuickCapture.QuickCaptureListTextSize = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureContentTextSize"/>
    public double QuickCaptureContentTextSize { get => QuickCapture.QuickCaptureContentTextSize; set => QuickCapture.QuickCaptureContentTextSize = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureEditorEnterBehavior"/>
    public string QuickCaptureEditorEnterBehavior { get => QuickCapture.QuickCaptureEditorEnterBehavior; set => QuickCapture.QuickCaptureEditorEnterBehavior = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureDefaultFormat"/>
    public string QuickCaptureDefaultFormat { get => QuickCapture.QuickCaptureDefaultFormat; set => QuickCapture.QuickCaptureDefaultFormat = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureWideLayout"/>
    public string QuickCaptureWideLayout { get => QuickCapture.QuickCaptureWideLayout; set => QuickCapture.QuickCaptureWideLayout = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureWideOpenMode"/>
    public string QuickCaptureWideOpenMode { get => QuickCapture.QuickCaptureWideOpenMode; set => QuickCapture.QuickCaptureWideOpenMode = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureAllowRemoteImages"/>
    public bool QuickCaptureAllowRemoteImages { get => QuickCapture.QuickCaptureAllowRemoteImages; set => QuickCapture.QuickCaptureAllowRemoteImages = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.AttachmentStorageMode"/>
    public string AttachmentStorageMode { get => QuickCapture.AttachmentStorageMode; set => QuickCapture.AttachmentStorageMode = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureDefaultView"/>
    public string QuickCaptureDefaultView { get => QuickCapture.QuickCaptureDefaultView; set => QuickCapture.QuickCaptureDefaultView = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureTabStyle"/>
    public string QuickCaptureTabStyle { get => QuickCapture.QuickCaptureTabStyle; set => QuickCapture.QuickCaptureTabStyle = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureShowTabBar"/>
    public bool QuickCaptureShowTabBar { get => QuickCapture.QuickCaptureShowTabBar; set => QuickCapture.QuickCaptureShowTabBar = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureShowRecordsTab"/>
    public bool QuickCaptureShowRecordsTab { get => QuickCapture.QuickCaptureShowRecordsTab; set => QuickCapture.QuickCaptureShowRecordsTab = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureShowPinnedTab"/>
    public bool QuickCaptureShowPinnedTab { get => QuickCapture.QuickCaptureShowPinnedTab; set => QuickCapture.QuickCaptureShowPinnedTab = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.QuickCaptureShowRecentTab"/>
    public bool QuickCaptureShowRecentTab { get => QuickCapture.QuickCaptureShowRecentTab; set => QuickCapture.QuickCaptureShowRecentTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoNewTaskPosition"/>
    public string TodoNewTaskPosition { get => Todo.TodoNewTaskPosition; set => Todo.TodoNewTaskPosition = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoTabStyle"/>
    public string TodoTabStyle { get => Todo.TodoTabStyle; set => Todo.TodoTabStyle = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowTabBar"/>
    public bool TodoShowTabBar { get => Todo.TodoShowTabBar; set => Todo.TodoShowTabBar = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowAllTab"/>
    public bool TodoShowAllTab { get => Todo.TodoShowAllTab; set => Todo.TodoShowAllTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowActiveTab"/>
    public bool TodoShowActiveTab { get => Todo.TodoShowActiveTab; set => Todo.TodoShowActiveTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowTodayTab"/>
    public bool TodoShowTodayTab { get => Todo.TodoShowTodayTab; set => Todo.TodoShowTodayTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowOverdueTab"/>
    public bool TodoShowOverdueTab { get => Todo.TodoShowOverdueTab; set => Todo.TodoShowOverdueTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowThisWeekTab"/>
    public bool TodoShowThisWeekTab { get => Todo.TodoShowThisWeekTab; set => Todo.TodoShowThisWeekTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowThisMonthTab"/>
    public bool TodoShowThisMonthTab { get => Todo.TodoShowThisMonthTab; set => Todo.TodoShowThisMonthTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowImportantTab"/>
    public bool TodoShowImportantTab { get => Todo.TodoShowImportantTab; set => Todo.TodoShowImportantTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowCompletedTab"/>
    public bool TodoShowCompletedTab { get => Todo.TodoShowCompletedTab; set => Todo.TodoShowCompletedTab = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoDefaultFilter"/>
    public string TodoDefaultFilter { get => Todo.TodoDefaultFilter; set => Todo.TodoDefaultFilter = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowCompletedTasks"/>
    public bool TodoShowCompletedTasks { get => Todo.TodoShowCompletedTasks; set => Todo.TodoShowCompletedTasks = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoItemPreviewLineCount"/>
    public int TodoItemPreviewLineCount { get => Todo.TodoItemPreviewLineCount; set => Todo.TodoItemPreviewLineCount = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoListTextSize"/>
    public double TodoListTextSize { get => Todo.TodoListTextSize; set => Todo.TodoListTextSize = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoContentTextSize"/>
    public double TodoContentTextSize { get => Todo.TodoContentTextSize; set => Todo.TodoContentTextSize = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoEditorEnterBehavior"/>
    public string TodoEditorEnterBehavior { get => Todo.TodoEditorEnterBehavior; set => Todo.TodoEditorEnterBehavior = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowFooterStats"/>
    public bool TodoShowFooterStats { get => Todo.TodoShowFooterStats; set => Todo.TodoShowFooterStats = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoShowClearCompletedButton"/>
    public bool TodoShowClearCompletedButton { get => Todo.TodoShowClearCompletedButton; set => Todo.TodoShowClearCompletedButton = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoReminderEnabled"/>
    public bool TodoReminderEnabled { get => Todo.TodoReminderEnabled; set => Todo.TodoReminderEnabled = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoDefaultReminderOffsetMinutes"/>
    public int TodoDefaultReminderOffsetMinutes { get => Todo.TodoDefaultReminderOffsetMinutes; set => Todo.TodoDefaultReminderOffsetMinutes = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoAllDayReminderEnabled"/>
    public bool TodoAllDayReminderEnabled { get => Todo.TodoAllDayReminderEnabled; set => Todo.TodoAllDayReminderEnabled = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoAllDayReminderTimeMinutes"/>
    public int TodoAllDayReminderTimeMinutes { get => Todo.TodoAllDayReminderTimeMinutes; set => Todo.TodoAllDayReminderTimeMinutes = value; }

    public bool TodoRecognizeTime { get => Todo.TodoRecognizeTime; set => Todo.TodoRecognizeTime = value; }

    public int TodoMorningMinutes { get => Todo.TodoMorningMinutes; set => Todo.TodoMorningMinutes = value; }

    public int TodoNoonMinutes { get => Todo.TodoNoonMinutes; set => Todo.TodoNoonMinutes = value; }

    public int TodoAfternoonMinutes { get => Todo.TodoAfternoonMinutes; set => Todo.TodoAfternoonMinutes = value; }

    public int TodoEveningMinutes { get => Todo.TodoEveningMinutes; set => Todo.TodoEveningMinutes = value; }

    public int TodoBedtimeMinutes { get => Todo.TodoBedtimeMinutes; set => Todo.TodoBedtimeMinutes = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoUseWideDetailPane"/>
    public bool TodoUseWideDetailPane { get => Todo.TodoUseWideDetailPane; set => Todo.TodoUseWideDetailPane = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoLayoutMode"/>
    public string TodoLayoutMode { get => Todo.TodoLayoutMode; set => Todo.TodoLayoutMode = value; }

    /// <inheritdoc cref="TodoSettingsSlice.TodoAutoSelectFirstInWideLayout"/>
    public bool TodoAutoSelectFirstInWideLayout { get => Todo.TodoAutoSelectFirstInWideLayout; set => Todo.TodoAutoSelectFirstInWideLayout = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicUseArtworkBackdrop"/>
    public bool MusicUseArtworkBackdrop { get => Music.MusicUseArtworkBackdrop; set => Music.MusicUseArtworkBackdrop = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicEnableCoverHoverMotion"/>
    public bool MusicEnableCoverHoverMotion { get => Music.MusicEnableCoverHoverMotion; set => Music.MusicEnableCoverHoverMotion = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicDisplayMode"/>
    public string MusicDisplayMode { get => Music.MusicDisplayMode; set => Music.MusicDisplayMode = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicHideTimelineWhenUnavailable"/>
    public bool MusicHideTimelineWhenUnavailable { get => Music.MusicHideTimelineWhenUnavailable; set => Music.MusicHideTimelineWhenUnavailable = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicShowLyrics"/>
    public bool MusicShowLyrics { get => Music.MusicShowLyrics; set => Music.MusicShowLyrics = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicShowCapsuleLyrics"/>
    public bool MusicShowCapsuleLyrics { get => Music.MusicShowCapsuleLyrics; set => Music.MusicShowCapsuleLyrics = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicLocalLyricsFolder"/>
    public string MusicLocalLyricsFolder { get => Music.MusicLocalLyricsFolder; set => Music.MusicLocalLyricsFolder = value; }

    public string MusicSpectrumIntensity { get => Music.MusicSpectrumIntensity; set => Music.MusicSpectrumIntensity = value; }
    public string MusicSourceMode { get => Music.MusicSourceMode; set => Music.MusicSourceMode = value; }
    public string MusicPinnedSourceAppId { get => Music.MusicPinnedSourceAppId; set => Music.MusicPinnedSourceAppId = value; }
    public string MusicAutoLyricsFolders { get => Music.MusicAutoLyricsFolders; set => Music.MusicAutoLyricsFolders = value; }
    public string MusicIgnoredLyricsFolders { get => Music.MusicIgnoredLyricsFolders; set => Music.MusicIgnoredLyricsFolders = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicSpectrumStyle"/>
    public string MusicSpectrumStyle { get => Music.MusicSpectrumStyle; set => Music.MusicSpectrumStyle = value; }

    /// <inheritdoc cref="MusicSettingsSlice.MusicSpectrumLiveAudioCapture"/>
    public bool MusicSpectrumLiveAudioCapture { get => Music.MusicSpectrumLiveAudioCapture; set => Music.MusicSpectrumLiveAudioCapture = value; }

    /// <inheritdoc cref="QuickCaptureSettingsSlice.LastQuickCaptureFileWidgetId"/>
    public string LastQuickCaptureFileWidgetId { get => QuickCapture.LastQuickCaptureFileWidgetId; set => QuickCapture.LastQuickCaptureFileWidgetId = value; }

    /// <inheritdoc cref="CoreSettingsSlice.GlobalHotkeyEnabled"/>
    public bool GlobalHotkeyEnabled { get => Core.GlobalHotkeyEnabled; set => Core.GlobalHotkeyEnabled = value; }

    /// <inheritdoc cref="CoreSettingsSlice.GlobalHotkeyActivationKind"/>
    public HotkeyActivationKind GlobalHotkeyActivationKind { get => Core.GlobalHotkeyActivationKind; set => Core.GlobalHotkeyActivationKind = value; }

    /// <inheritdoc cref="CoreSettingsSlice.GlobalHotkeyModifiers"/>
    public int GlobalHotkeyModifiers { get => Core.GlobalHotkeyModifiers; set => Core.GlobalHotkeyModifiers = value; }

    /// <inheritdoc cref="CoreSettingsSlice.GlobalHotkeyKey"/>
    public int GlobalHotkeyKey { get => Core.GlobalHotkeyKey; set => Core.GlobalHotkeyKey = value; }

    /// <inheritdoc cref="CoreSettingsSlice.DesktopDoubleClickEnabled"/>
    public bool DesktopDoubleClickEnabled { get => Core.DesktopDoubleClickEnabled; set => Core.DesktopDoubleClickEnabled = value; }

    /// <inheritdoc cref="CoreSettingsSlice.HasCompletedOnboarding"/>
    public bool HasCompletedOnboarding { get => Core.HasCompletedOnboarding; set => Core.HasCompletedOnboarding = value; }

    /// <inheritdoc cref="CoreSettingsSlice.OnboardingStepIndex"/>
    public int OnboardingStepIndex { get => Core.OnboardingStepIndex; set => Core.OnboardingStepIndex = value; }

    /// <inheritdoc cref="CoreSettingsSlice.CompletedOnboardingVersion"/>
    public int CompletedOnboardingVersion { get => Core.CompletedOnboardingVersion; set => Core.CompletedOnboardingVersion = value; }

    /// <inheritdoc cref="CoreSettingsSlice.HasResolvedInitialFileWidgetSetup"/>
    public bool HasResolvedInitialFileWidgetSetup { get => Core.HasResolvedInitialFileWidgetSetup; set => Core.HasResolvedInitialFileWidgetSetup = value; }

    /// <inheritdoc cref="CoreSettingsSlice.FullyElevatedNoticeAcknowledgedUtcTicks"/>
    public long? FullyElevatedNoticeAcknowledgedUtcTicks { get => Core.FullyElevatedNoticeAcknowledgedUtcTicks; set => Core.FullyElevatedNoticeAcknowledgedUtcTicks = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.DefaultWidgetWidth"/>
    public double DefaultWidgetWidth { get => WidgetShell.DefaultWidgetWidth; set => WidgetShell.DefaultWidgetWidth = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.DefaultWidgetHeight"/>
    public double DefaultWidgetHeight { get => WidgetShell.DefaultWidgetHeight; set => WidgetShell.DefaultWidgetHeight = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetOpacity"/>
    public double WidgetOpacity { get => WidgetShell.WidgetOpacity; set => WidgetShell.WidgetOpacity = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetMaterialType"/>
    public string WidgetMaterialType { get => WidgetShell.WidgetMaterialType; set => WidgetShell.WidgetMaterialType = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetMaterialIntensity"/>
    public double WidgetMaterialIntensity { get => WidgetShell.WidgetMaterialIntensity; set => WidgetShell.WidgetMaterialIntensity = value; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WidgetMicaSource { get => WidgetShell.WidgetMicaSource; set => WidgetShell.WidgetMicaSource = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetForegroundMode"/>
    public string WidgetForegroundMode { get => WidgetShell.WidgetForegroundMode; set => WidgetShell.WidgetForegroundMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetForegroundColor"/>
    public string WidgetForegroundColor { get => WidgetShell.WidgetForegroundColor; set => WidgetShell.WidgetForegroundColor = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBorderColorMode"/>
    public string WidgetBorderColorMode { get => WidgetShell.WidgetBorderColorMode; set => WidgetShell.WidgetBorderColorMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBorderStyle"/>
    public string WidgetBorderStyle { get => WidgetShell.WidgetBorderStyle; set => WidgetShell.WidgetBorderStyle = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBackgroundMode"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WidgetBackgroundMode { get => WidgetShell.WidgetBackgroundMode; set => WidgetShell.WidgetBackgroundMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBackgroundUnifiedImage"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WidgetBackgroundUnifiedImage { get => WidgetShell.WidgetBackgroundUnifiedImage; set => WidgetShell.WidgetBackgroundUnifiedImage = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBackgroundPanoramaImage"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WidgetBackgroundPanoramaImage { get => WidgetShell.WidgetBackgroundPanoramaImage; set => WidgetShell.WidgetBackgroundPanoramaImage = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBackgroundDim"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public double? WidgetBackgroundDim { get => WidgetShell.WidgetBackgroundDim; set => WidgetShell.WidgetBackgroundDim = value; }

    public double WidgetBackgroundImageTransparency
    {
        get => WidgetShell.WidgetBackgroundImageTransparency;
        set => WidgetShell.WidgetBackgroundImageTransparency = value;
    }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetBackgroundUnifiedFit"/>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WidgetBackgroundUnifiedFit { get => WidgetShell.WidgetBackgroundUnifiedFit; set => WidgetShell.WidgetBackgroundUnifiedFit = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetTextShadowEnabled"/>
    public bool WidgetTextShadowEnabled { get => WidgetShell.WidgetTextShadowEnabled; set => WidgetShell.WidgetTextShadowEnabled = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCornerPreference"/>
    public string WidgetCornerPreference { get => WidgetShell.WidgetCornerPreference; set => WidgetShell.WidgetCornerPreference = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetAnimationEffect"/>
    public string WidgetAnimationEffect { get => WidgetShell.WidgetAnimationEffect; set => WidgetShell.WidgetAnimationEffect = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetAnimationSpeed"/>
    public string WidgetAnimationSpeed { get => WidgetShell.WidgetAnimationSpeed; set => WidgetShell.WidgetAnimationSpeed = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetAnimationSlideDirection"/>
    public string WidgetAnimationSlideDirection { get => WidgetShell.WidgetAnimationSlideDirection; set => WidgetShell.WidgetAnimationSlideDirection = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetAnimationEasingIntensity"/>
    public string WidgetAnimationEasingIntensity { get => WidgetShell.WidgetAnimationEasingIntensity; set => WidgetShell.WidgetAnimationEasingIntensity = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetAnimationStaggerEnabled"/>
    public bool WidgetAnimationStaggerEnabled { get => WidgetShell.WidgetAnimationStaggerEnabled; set => WidgetShell.WidgetAnimationStaggerEnabled = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetLayerMode"/>
    public string WidgetLayerMode { get => WidgetShell.WidgetLayerMode; set => WidgetShell.WidgetLayerMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.DynamicClickRaiseScope"/>
    public string DynamicClickRaiseScope { get => WidgetShell.DynamicClickRaiseScope; set => WidgetShell.DynamicClickRaiseScope = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.KeepWidgetsVisibleOnShowDesktop"/>
    public bool KeepWidgetsVisibleOnShowDesktop { get => WidgetShell.KeepWidgetsVisibleOnShowDesktop; set => WidgetShell.KeepWidgetsVisibleOnShowDesktop = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.DisplayWidgetChromeMode"/>
    public string DisplayWidgetChromeMode { get => WidgetShell.DisplayWidgetChromeMode; set => WidgetShell.DisplayWidgetChromeMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.InteractiveWidgetChromeMode"/>
    public string InteractiveWidgetChromeMode { get => WidgetShell.InteractiveWidgetChromeMode; set => WidgetShell.InteractiveWidgetChromeMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCollapseBehavior"/>
    public string WidgetCollapseBehavior { get => WidgetShell.WidgetCollapseBehavior; set => WidgetShell.WidgetCollapseBehavior = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.LegacyWidgetCapsuleModeEnabled"/>
    [JsonPropertyName("widgetCapsuleModeEnabled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyWidgetCapsuleModeEnabled { get => WidgetShell.LegacyWidgetCapsuleModeEnabled; set => WidgetShell.LegacyWidgetCapsuleModeEnabled = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactWidthMode"/>
    public string WidgetCompactWidthMode { get => WidgetShell.WidgetCompactWidthMode; set => WidgetShell.WidgetCompactWidthMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactExpansionDirection"/>
    public string WidgetCompactExpansionDirection { get => WidgetShell.WidgetCompactExpansionDirection; set => WidgetShell.WidgetCompactExpansionDirection = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleArrangementMode"/>
    public string WidgetCapsuleArrangementMode { get => WidgetShell.WidgetCapsuleArrangementMode; set => WidgetShell.WidgetCapsuleArrangementMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleBarSpacing"/>
    public double WidgetCapsuleBarSpacing { get => WidgetShell.WidgetCapsuleBarSpacing; set => WidgetShell.WidgetCapsuleBarSpacing = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleBarPlacement"/>
    public string WidgetCapsuleBarPlacement { get => WidgetShell.WidgetCapsuleBarPlacement; set => WidgetShell.WidgetCapsuleBarPlacement = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleBarDirection"/>
    public string WidgetCapsuleBarDirection { get => WidgetShell.WidgetCapsuleBarDirection; set => WidgetShell.WidgetCapsuleBarDirection = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleBarOrder"/>
    public List<string> WidgetCapsuleBarOrder { get => WidgetShell.WidgetCapsuleBarOrder; set => WidgetShell.WidgetCapsuleBarOrder = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCapsuleFreePlacements"/>
    public Dictionary<string, WidgetCompactPlacement> WidgetCapsuleFreePlacements { get => WidgetShell.WidgetCapsuleFreePlacements; set => WidgetShell.WidgetCapsuleFreePlacements = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCollapsedStyle"/>
    public string WidgetCollapsedStyle { get => WidgetShell.WidgetCollapsedStyle; set => WidgetShell.WidgetCollapsedStyle = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactContentMode"/>
    public string WidgetCompactContentMode { get => WidgetShell.WidgetCompactContentMode; set => WidgetShell.WidgetCompactContentMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactHideSensitiveContent"/>
    public bool WidgetCompactHideSensitiveContent { get => WidgetShell.WidgetCompactHideSensitiveContent; set => WidgetShell.WidgetCompactHideSensitiveContent = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactSettingsVersion"/>
    public int WidgetCompactSettingsVersion { get => WidgetShell.WidgetCompactSettingsVersion; set => WidgetShell.WidgetCompactSettingsVersion = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactAnimationEffect"/>
    public string WidgetCompactAnimationEffect { get => WidgetShell.WidgetCompactAnimationEffect; set => WidgetShell.WidgetCompactAnimationEffect = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactAnimationDurationMs"/>
    public int WidgetCompactAnimationDurationMs { get => WidgetShell.WidgetCompactAnimationDurationMs; set => WidgetShell.WidgetCompactAnimationDurationMs = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactExpandDelayMs"/>
    public int WidgetCompactExpandDelayMs { get => WidgetShell.WidgetCompactExpandDelayMs; set => WidgetShell.WidgetCompactExpandDelayMs = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactCollapseDelayMs"/>
    public int WidgetCompactCollapseDelayMs { get => WidgetShell.WidgetCompactCollapseDelayMs; set => WidgetShell.WidgetCompactCollapseDelayMs = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetCompactMediaCornerMode"/>
    public string WidgetCompactMediaCornerMode { get => WidgetShell.WidgetCompactMediaCornerMode; set => WidgetShell.WidgetCompactMediaCornerMode = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetTitleIconMode"/>
    public string WidgetTitleIconMode { get => WidgetShell.WidgetTitleIconMode; set => WidgetShell.WidgetTitleIconMode = value; }

    public string WidgetTitleAlignment { get => WidgetShell.WidgetTitleAlignment; set => WidgetShell.WidgetTitleAlignment = value; }
    public double WidgetTitleFontSize { get => WidgetShell.WidgetTitleFontSize; set => WidgetShell.WidgetTitleFontSize = value; }
    public double WidgetTitleOpacity { get => WidgetShell.WidgetTitleOpacity; set => WidgetShell.WidgetTitleOpacity = value; }
    public double WidgetCompactHeight { get => WidgetShell.WidgetCompactHeight; set => WidgetShell.WidgetCompactHeight = value; }
    public bool WidgetCompactHeightIsCustom { get => WidgetShell.WidgetCompactHeightIsCustom; set => WidgetShell.WidgetCompactHeightIsCustom = value; }
    public double WidgetCompactCustomHeight { get => WidgetShell.WidgetCompactCustomHeight; set => WidgetShell.WidgetCompactCustomHeight = value; }
    public bool FileGridSnapEnabled { get => WidgetShell.FileGridSnapEnabled; set => WidgetShell.FileGridSnapEnabled = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.DoubleClickToOpen"/>
    public bool DoubleClickToOpen { get => FileWidget.DoubleClickToOpen; set => FileWidget.DoubleClickToOpen = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileWidgetFolderOpenBehavior"/>
    public string FileWidgetFolderOpenBehavior { get => FileWidget.FileWidgetFolderOpenBehavior; set => FileWidget.FileWidgetFolderOpenBehavior = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileItemSystemContextMenuEnabled"/>
    public bool FileItemSystemContextMenuEnabled { get => FileWidget.FileItemSystemContextMenuEnabled; set => FileWidget.FileItemSystemContextMenuEnabled = value; }

    public string FileMenuToolbarLayout { get => FileWidget.FileMenuToolbarLayout; set => FileWidget.FileMenuToolbarLayout = value; }
    public List<FileMenuEntrySetting> FileMenuEntries { get => FileWidget.FileMenuEntries; set => FileWidget.FileMenuEntries = value; }

    public string FileMenuArchiveTool { get => FileWidget.FileMenuArchiveTool; set => FileWidget.FileMenuArchiveTool = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.HideShortcutArrowOverlay"/>
    public bool HideShortcutArrowOverlay { get => FileWidget.HideShortcutArrowOverlay; set => FileWidget.HideShortcutArrowOverlay = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ShowImageFilesAsIcons"/>
    public bool ShowImageFilesAsIcons { get => FileWidget.ShowImageFilesAsIcons; set => FileWidget.ShowImageFilesAsIcons = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.ShowHoverButtons"/>
    public bool ShowHoverButtons { get => WidgetShell.ShowHoverButtons; set => WidgetShell.ShowHoverButtons = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetHoverButtonActions"/>
    public string WidgetHoverButtonActions { get => WidgetShell.WidgetHoverButtonActions; set => WidgetShell.WidgetHoverButtonActions = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.ResizeSnapEnabled"/>
    public bool ResizeSnapEnabled { get => WidgetShell.ResizeSnapEnabled; set => WidgetShell.ResizeSnapEnabled = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.WidgetSnapSpacing"/>
    public double WidgetSnapSpacing { get => WidgetShell.WidgetSnapSpacing; set => WidgetShell.WidgetSnapSpacing = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ShowListItemDetails"/>
    public bool ShowListItemDetails { get => FileWidget.ShowListItemDetails; set => FileWidget.ShowListItemDetails = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ShowFileItemPathTooltips"/>
    public bool ShowFileItemPathTooltips { get => FileWidget.ShowFileItemPathTooltips; set => FileWidget.ShowFileItemPathTooltips = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ShowFileWidgetScrollBar"/>
    public bool ShowFileWidgetScrollBar { get => FileWidget.ShowFileWidgetScrollBar; set => FileWidget.ShowFileWidgetScrollBar = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStacksEnabled"/>
    public bool FileStacksEnabled { get => FileWidget.FileStacksEnabled; set => FileWidget.FileStacksEnabled = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackAutoStacking"/>
    public bool FileStackAutoStacking { get => FileWidget.FileStackAutoStacking; set => FileWidget.FileStackAutoStacking = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackGroupBy"/>
    public string FileStackGroupBy { get => FileWidget.FileStackGroupBy; set => FileWidget.FileStackGroupBy = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackThreshold"/>
    public int FileStackThreshold { get => FileWidget.FileStackThreshold; set => FileWidget.FileStackThreshold = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackOrderBy"/>
    public string FileStackOrderBy { get => FileWidget.FileStackOrderBy; set => FileWidget.FileStackOrderBy = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackOpenMode"/>
    public string FileStackOpenMode { get => FileWidget.FileStackOpenMode; set => FileWidget.FileStackOpenMode = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackPopoverLayout"/>
    public string FileStackPopoverLayout { get => FileWidget.FileStackPopoverLayout; set => FileWidget.FileStackPopoverLayout = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackPopoverStyle"/>
    public string FileStackPopoverStyle { get => FileWidget.FileStackPopoverStyle; set => FileWidget.FileStackPopoverStyle = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackCustomRules"/>
    public List<FileStackCustomRule> FileStackCustomRules { get => FileWidget.FileStackCustomRules; set => FileWidget.FileStackCustomRules = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileStackUnmatchedBehavior"/>
    public string FileStackUnmatchedBehavior { get => FileWidget.FileStackUnmatchedBehavior; set => FileWidget.FileStackUnmatchedBehavior = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ManagedDropAction"/>
    public string ManagedDropAction { get => FileWidget.ManagedDropAction; set => FileWidget.ManagedDropAction = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ManagedDragOutAction"/>
    public string ManagedDragOutAction { get => FileWidget.ManagedDragOutAction; set => FileWidget.ManagedDragOutAction = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.DragOutModifierTipEnabled"/>
    public bool DragOutModifierTipEnabled { get => FileWidget.DragOutModifierTipEnabled; set => FileWidget.DragOutModifierTipEnabled = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.DragOutResultHintEnabled"/>
    public bool DragOutResultHintEnabled { get => FileWidget.DragOutResultHintEnabled; set => FileWidget.DragOutResultHintEnabled = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.DefaultManagedStorageRootPath"/>
    public string DefaultManagedStorageRootPath { get => FileWidget.DefaultManagedStorageRootPath; set => FileWidget.DefaultManagedStorageRootPath = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ManagedStorageDesktopShortcutEnabled"/>
    public bool ManagedStorageDesktopShortcutEnabled { get => FileWidget.ManagedStorageDesktopShortcutEnabled; set => FileWidget.ManagedStorageDesktopShortcutEnabled = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ManagedStorageDesktopShortcutPath"/>
    public string ManagedStorageDesktopShortcutPath { get => FileWidget.ManagedStorageDesktopShortcutPath; set => FileWidget.ManagedStorageDesktopShortcutPath = value; }

    /// <inheritdoc cref="BackupSettingsSlice.AutomaticBackupEnabled"/>
    public bool AutomaticBackupEnabled { get => Backup.AutomaticBackupEnabled; set => Backup.AutomaticBackupEnabled = value; }

    /// <inheritdoc cref="BackupSettingsSlice.AutomaticBackupIntervalMinutes"/>
    public int AutomaticBackupIntervalMinutes { get => Backup.AutomaticBackupIntervalMinutes; set => Backup.AutomaticBackupIntervalMinutes = value; }

    /// <inheritdoc cref="BackupSettingsSlice.AutomaticBackupRetentionCount"/>
    public int AutomaticBackupRetentionCount { get => Backup.AutomaticBackupRetentionCount; set => Backup.AutomaticBackupRetentionCount = value; }

    /// <inheritdoc cref="BackupSettingsSlice.AutomaticBackupDirectory"/>
    public string AutomaticBackupDirectory { get => Backup.AutomaticBackupDirectory; set => Backup.AutomaticBackupDirectory = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.RecentOrganizationHistory"/>
    public List<OrganizationHistoryEntry> RecentOrganizationHistory { get => DesktopOrganization.RecentOrganizationHistory; set => DesktopOrganization.RecentOrganizationHistory = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopOrganizationRules"/>
    public List<DesktopOrganizationRule> DesktopOrganizationRules { get => DesktopOrganization.DesktopOrganizationRules; set => DesktopOrganization.DesktopOrganizationRules = value; }

    // A 1.6.5 reader treats this key as permission to move personal files.
    // Never grant that permission for a public-only configuration.
    [JsonInclude, JsonPropertyName("desktopAutoOrganizationEnabled")]
    internal bool LegacyPersonalDesktopEnabled
    {
        get => DesktopOrganization.DesktopAutoOrganizationEnabled && DesktopOrganization.DesktopAutoOrganizePersonal;
        set => DesktopOrganization.ReadLegacyPersonalSwitch(value);
    }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopAutoOrganizationEnabled"/>
    [JsonPropertyName("desktopAutoOrganizationMasterEnabled")]
    public bool DesktopAutoOrganizationEnabled { get => DesktopOrganization.DesktopAutoOrganizationEnabled; set => DesktopOrganization.DesktopAutoOrganizationEnabled = value; }

    public bool DesktopAutoOrganizePersonal { get => DesktopOrganization.DesktopAutoOrganizePersonal; set => DesktopOrganization.DesktopAutoOrganizePersonal = value; }

    public bool DesktopAutoOrganizePublicShortcuts { get => DesktopOrganization.DesktopAutoOrganizePublicShortcuts; set => DesktopOrganization.DesktopAutoOrganizePublicShortcuts = value; }

    public DateTimeOffset? DesktopPublicShortcutsBaselineUtc { get => DesktopOrganization.DesktopPublicShortcutsBaselineUtc; set => DesktopOrganization.DesktopPublicShortcutsBaselineUtc = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopAutoOrganizationDelaySeconds"/>
    public int DesktopAutoOrganizationDelaySeconds { get => DesktopOrganization.DesktopAutoOrganizationDelaySeconds; set => DesktopOrganization.DesktopAutoOrganizationDelaySeconds = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopAutoOrganizationBaselineUtc"/>
    public DateTimeOffset? DesktopAutoOrganizationBaselineUtc { get => DesktopOrganization.DesktopAutoOrganizationBaselineUtc; set => DesktopOrganization.DesktopAutoOrganizationBaselineUtc = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopShortcutAutoUpdateEnabled"/>
    public bool DesktopShortcutAutoUpdateEnabled { get => DesktopOrganization.DesktopShortcutAutoUpdateEnabled; set => DesktopOrganization.DesktopShortcutAutoUpdateEnabled = value; }

    /// <inheritdoc cref="DesktopOrganizationSettingsSlice.DesktopShortcutAutoUpdateBaselineUtc"/>
    public DateTimeOffset? DesktopShortcutAutoUpdateBaselineUtc { get => DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc; set => DesktopOrganization.DesktopShortcutAutoUpdateBaselineUtc = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.IconSize"/>
    public double IconSize { get => WidgetShell.IconSize; set => WidgetShell.IconSize = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.TextSize"/>
    public double TextSize { get => WidgetShell.TextSize; set => WidgetShell.TextSize = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.LayoutDensity"/>
    public string LayoutDensity { get => WidgetShell.LayoutDensity; set => WidgetShell.LayoutDensity = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.LayoutDensityScale"/>
    public double LayoutDensityScale { get => WidgetShell.LayoutDensityScale; set => WidgetShell.LayoutDensityScale = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.HorizontalSpacingScale"/>
    public double HorizontalSpacingScale { get => WidgetShell.HorizontalSpacingScale; set => WidgetShell.HorizontalSpacingScale = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.VerticalSpacingScale"/>
    public double VerticalSpacingScale { get => WidgetShell.VerticalSpacingScale; set => WidgetShell.VerticalSpacingScale = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileNameWidthScale"/>
    public double FileNameWidthScale { get => FileWidget.FileNameWidthScale; set => FileWidget.FileNameWidthScale = value; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Contracts.FileIconProfile? FileIconProfile { get => FileWidget.FileIconProfile; set => FileWidget.FileIconProfile = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.FileNameLineCount"/>
    public int FileNameLineCount { get => FileWidget.FileNameLineCount; set => FileWidget.FileNameLineCount = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.ShowFileExtensions"/>
    public bool ShowFileExtensions { get => FileWidget.ShowFileExtensions; set => FileWidget.ShowFileExtensions = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.HideShortcutExtensionWhenShowingFileExtensions"/>
    public bool HideShortcutExtensionWhenShowingFileExtensions { get => FileWidget.HideShortcutExtensionWhenShowingFileExtensions; set => FileWidget.HideShortcutExtensionWhenShowingFileExtensions = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.Widgets"/>
    public List<WidgetConfig> Widgets { get => WidgetLayout.Widgets; set => WidgetLayout.Widgets = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetDefaultBoundScreenId"/>
    public string? WidgetDefaultBoundScreenId
    {
        get => WidgetLayout.WidgetDefaultBoundScreenId;
        set => WidgetLayout.WidgetDefaultBoundScreenId = value;
    }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetNewPlacementTarget"/>
    public string WidgetNewPlacementTarget
    {
        get => WidgetLayout.WidgetNewPlacementTarget;
        set => WidgetLayout.WidgetNewPlacementTarget = value;
    }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetDisplayDisconnectBehavior"/>
    public string WidgetDisplayDisconnectBehavior
    {
        get => WidgetLayout.WidgetDisplayDisconnectBehavior;
        set => WidgetLayout.WidgetDisplayDisconnectBehavior = value;
    }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetDisplayScalingMode"/>
    public string WidgetDisplayScalingMode
    {
        get => WidgetLayout.WidgetDisplayScalingMode;
        set => WidgetLayout.WidgetDisplayScalingMode = value;
    }

    public bool AdaptiveDisplayLayout
    {
        get => WidgetLayout.AdaptiveDisplayLayout;
        set => WidgetLayout.AdaptiveDisplayLayout = value;
    }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroups"/>
    public List<WidgetGroupConfig> WidgetGroups { get => WidgetLayout.WidgetGroups; set => WidgetLayout.WidgetGroups = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetTopologyLayouts"/>
    public Dictionary<string, WidgetTopologyLayoutProfile> WidgetTopologyLayouts { get => WidgetLayout.WidgetTopologyLayouts; set => WidgetLayout.WidgetTopologyLayouts = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.ActiveWidgetTopologyKey"/>
    public string? ActiveWidgetTopologyKey { get => WidgetLayout.ActiveWidgetTopologyKey; set => WidgetLayout.ActiveWidgetTopologyKey = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupsEnabled"/>
    public bool WidgetGroupsEnabled { get => WidgetLayout.WidgetGroupsEnabled; set => WidgetLayout.WidgetGroupsEnabled = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupDefaultNavigationStyle"/>
    public string WidgetGroupDefaultNavigationStyle { get => WidgetLayout.WidgetGroupDefaultNavigationStyle; set => WidgetLayout.WidgetGroupDefaultNavigationStyle = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupDefaultTitleDisplayMode"/>
    public string WidgetGroupDefaultTitleDisplayMode { get => WidgetLayout.WidgetGroupDefaultTitleDisplayMode; set => WidgetLayout.WidgetGroupDefaultTitleDisplayMode = value; }

    public WidgetStackOptions WidgetGroupStackOptions { get => WidgetLayout.WidgetGroupStackOptions; set => WidgetLayout.WidgetGroupStackOptions = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupWheelSwitchEnabled"/>
    public bool WidgetGroupWheelSwitchEnabled { get => WidgetLayout.WidgetGroupWheelSwitchEnabled; set => WidgetLayout.WidgetGroupWheelSwitchEnabled = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupHoverSwitchEnabled"/>
    public bool WidgetGroupHoverSwitchEnabled { get => WidgetLayout.WidgetGroupHoverSwitchEnabled; set => WidgetLayout.WidgetGroupHoverSwitchEnabled = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.WidgetGroupSwitchAnimationStyle"/>
    public string WidgetGroupSwitchAnimationStyle { get => WidgetLayout.WidgetGroupSwitchAnimationStyle; set => WidgetLayout.WidgetGroupSwitchAnimationStyle = value; }

    /// <inheritdoc cref="WidgetShellSettingsSlice.FocusClickedWidgetOnRaise"/>
    public bool FocusClickedWidgetOnRaise { get => WidgetShell.FocusClickedWidgetOnRaise; set => WidgetShell.FocusClickedWidgetOnRaise = value; }

    /// <inheritdoc cref="WidgetLayoutSettingsSlice.DeletedWidgetIds"/>
    public List<string> DeletedWidgetIds { get => WidgetLayout.DeletedWidgetIds; set => WidgetLayout.DeletedWidgetIds = value; }

    // ─── Weather Widget Settings ───────────────────────────────────
    public List<WeatherPlace> WeatherPlaces { get => Weather.WeatherPlaces; set => Weather.WeatherPlaces = value; }
    public string WeatherDefaultPlaceId { get => Weather.WeatherDefaultPlaceId; set => Weather.WeatherDefaultPlaceId = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherAutoLocation"/>
    public bool WeatherAutoLocation { get => Weather.WeatherAutoLocation; set => Weather.WeatherAutoLocation = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherCityName"/>
    public string WeatherCityName { get => Weather.WeatherCityName; set => Weather.WeatherCityName = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherLatitude"/>
    public double WeatherLatitude { get => Weather.WeatherLatitude; set => Weather.WeatherLatitude = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherLongitude"/>
    public double WeatherLongitude { get => Weather.WeatherLongitude; set => Weather.WeatherLongitude = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherTemperatureUnit"/>
    public string WeatherTemperatureUnit { get => Weather.WeatherTemperatureUnit; set => Weather.WeatherTemperatureUnit = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherWindSpeedUnit"/>
    public string WeatherWindSpeedUnit { get => Weather.WeatherWindSpeedUnit; set => Weather.WeatherWindSpeedUnit = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherDataSource"/>
    public string WeatherDataSource { get => Weather.WeatherDataSource; set => Weather.WeatherDataSource = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherDefaultView"/>
    public string WeatherDefaultView { get => Weather.WeatherDefaultView; set => Weather.WeatherDefaultView = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherSkin"/>
    public string WeatherSkin { get => Weather.WeatherSkin; set => Weather.WeatherSkin = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherIconStyle"/>
    public string WeatherIconStyle { get => Weather.WeatherIconStyle; set => Weather.WeatherIconStyle = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowForecast"/>
    public bool WeatherShowForecast { get => Weather.WeatherShowForecast; set => Weather.WeatherShowForecast = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowSunrise"/>
    public bool WeatherShowSunrise { get => Weather.WeatherShowSunrise; set => Weather.WeatherShowSunrise = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowUvIndex"/>
    public bool WeatherShowUvIndex { get => Weather.WeatherShowUvIndex; set => Weather.WeatherShowUvIndex = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowPrecipitation"/>
    public bool WeatherShowPrecipitation { get => Weather.WeatherShowPrecipitation; set => Weather.WeatherShowPrecipitation = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowHumidity"/>
    public bool WeatherShowHumidity { get => Weather.WeatherShowHumidity; set => Weather.WeatherShowHumidity = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowWind"/>
    public bool WeatherShowWind { get => Weather.WeatherShowWind; set => Weather.WeatherShowWind = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherShowPressure"/>
    public bool WeatherShowPressure { get => Weather.WeatherShowPressure; set => Weather.WeatherShowPressure = value; }

    /// <inheritdoc cref="WeatherSettingsSlice.WeatherRefreshIntervalMinutes"/>
    public int WeatherRefreshIntervalMinutes { get => Weather.WeatherRefreshIntervalMinutes; set => Weather.WeatherRefreshIntervalMinutes = value; }

    // ─── Search Settings ───────────────────────────────────────────────
    /// <inheritdoc cref="SearchSettingsSlice.SearchHotkeyEnabled"/>
    public bool SearchHotkeyEnabled { get => Search.SearchHotkeyEnabled; set => Search.SearchHotkeyEnabled = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchHotkeyActivationKind"/>
    public HotkeyActivationKind SearchHotkeyActivationKind { get => Search.SearchHotkeyActivationKind; set => Search.SearchHotkeyActivationKind = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchHotkeyModifiers"/>
    public int SearchHotkeyModifiers { get => Search.SearchHotkeyModifiers; set => Search.SearchHotkeyModifiers = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchHotkeyKey"/>
    public int SearchHotkeyKey { get => Search.SearchHotkeyKey; set => Search.SearchHotkeyKey = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDisplayMode"/>
    public string SearchDisplayMode { get => Search.SearchDisplayMode; set => Search.SearchDisplayMode = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchIncludeDeskBoxContent"/>
    public bool SearchIncludeDeskBoxContent { get => Search.SearchIncludeDeskBoxContent; set => Search.SearchIncludeDeskBoxContent = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchEverythingEnabled"/>
    public bool SearchEverythingEnabled { get => Search.SearchEverythingEnabled; set => Search.SearchEverythingEnabled = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchFileIndexProvider"/>
    public string SearchFileIndexProvider { get => Search.SearchFileIndexProvider; set => Search.SearchFileIndexProvider = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchEverythingExecutablePath"/>
    public string SearchEverythingExecutablePath { get => Search.SearchEverythingExecutablePath; set => Search.SearchEverythingExecutablePath = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchEverythingAdvancedSyntaxEnabled"/>
    public bool SearchEverythingAdvancedSyntaxEnabled { get => Search.SearchEverythingAdvancedSyntaxEnabled; set => Search.SearchEverythingAdvancedSyntaxEnabled = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchShowRecommendations"/>
    public bool SearchShowRecommendations { get => Search.SearchShowRecommendations; set => Search.SearchShowRecommendations = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchShowResumeBubble"/>
    public bool SearchShowResumeBubble { get => Search.SearchShowResumeBubble; set => Search.SearchShowResumeBubble = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchPopupAutoHide"/>
    public bool SearchPopupAutoHide { get => Search.SearchPopupAutoHide; set => Search.SearchPopupAutoHide = value; }

    public bool SearchOpenOnSingleClick { get => Search.SearchOpenOnSingleClick; set => Search.SearchOpenOnSingleClick = value; }
    public bool SearchPopupFollowPointer { get => Search.SearchPopupFollowPointer; set => Search.SearchPopupFollowPointer = value; }
    public string SearchResultDensity { get => Search.SearchResultDensity; set => Search.SearchResultDensity = value; }
    public bool SearchSolidFollowOpacity { get => Search.SearchSolidFollowOpacity; set => Search.SearchSolidFollowOpacity = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchSaveHistory"/>
    public bool SearchSaveHistory { get => Search.SearchSaveHistory; set => Search.SearchSaveHistory = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchMaxResults"/>
    public int SearchMaxResults { get => Search.SearchMaxResults; set => Search.SearchMaxResults = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDefaultTab"/>
    public string SearchDefaultTab { get => Search.SearchDefaultTab; set => Search.SearchDefaultTab = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchAppIconAnimation"/>
    public int SearchAppIconAnimation { get => Search.SearchAppIconAnimation; set => Search.SearchAppIconAnimation = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchPopupCustomX"/>
    public int? SearchPopupCustomX { get => Search.SearchPopupCustomX; set => Search.SearchPopupCustomX = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchPopupCustomY"/>
    public int? SearchPopupCustomY { get => Search.SearchPopupCustomY; set => Search.SearchPopupCustomY = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchPopupCustomWidth"/>
    public int? SearchPopupCustomWidth { get => Search.SearchPopupCustomWidth; set => Search.SearchPopupCustomWidth = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchPopupCustomHeight"/>
    public int? SearchPopupCustomHeight { get => Search.SearchPopupCustomHeight; set => Search.SearchPopupCustomHeight = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchCategoryBarMode"/>
    public string SearchCategoryBarMode { get => Search.SearchCategoryBarMode; set => Search.SearchCategoryBarMode = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchShowSortHeader"/>
    public bool SearchShowSortHeader { get => Search.SearchShowSortHeader; set => Search.SearchShowSortHeader = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDefaultSortColumn"/>
    public string SearchDefaultSortColumn { get => Search.SearchDefaultSortColumn; set => Search.SearchDefaultSortColumn = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchIncludeClipboard"/>
    public bool SearchIncludeClipboard { get => Search.SearchIncludeClipboard; set => Search.SearchIncludeClipboard = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchIncludeCalculator"/>
    public bool SearchIncludeCalculator { get => Search.SearchIncludeCalculator; set => Search.SearchIncludeCalculator = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchShowDetailsPane"/>
    public bool SearchShowDetailsPane { get => Search.SearchShowDetailsPane; set => Search.SearchShowDetailsPane = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchIncludeWebFallback"/>
    public bool SearchIncludeWebFallback { get => Search.SearchIncludeWebFallback; set => Search.SearchIncludeWebFallback = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDefaultWebEngine"/>
    public string SearchDefaultWebEngine { get => Search.SearchDefaultWebEngine; set => Search.SearchDefaultWebEngine = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchCustomWebUrl"/>
    public string SearchCustomWebUrl { get => Search.SearchCustomWebUrl; set => Search.SearchCustomWebUrl = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchQuickCreateTodoEnabled"/>
    public bool SearchQuickCreateTodoEnabled { get => Search.SearchQuickCreateTodoEnabled; set => Search.SearchQuickCreateTodoEnabled = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchQuickCreateNoteEnabled"/>
    public bool SearchQuickCreateNoteEnabled { get => Search.SearchQuickCreateNoteEnabled; set => Search.SearchQuickCreateNoteEnabled = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchQuickCreateDisplayMode"/>
    public string SearchQuickCreateDisplayMode { get => Search.SearchQuickCreateDisplayMode; set => Search.SearchQuickCreateDisplayMode = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchQuickCreateDefaultTarget"/>
    public string SearchQuickCreateDefaultTarget { get => Search.SearchQuickCreateDefaultTarget; set => Search.SearchQuickCreateDefaultTarget = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchQuickCreateShowHud"/>
    public bool SearchQuickCreateShowHud { get => Search.SearchQuickCreateShowHud; set => Search.SearchQuickCreateShowHud = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchCategoryLayout"/>
    public string SearchCategoryLayout { get => Search.SearchCategoryLayout; set => Search.SearchCategoryLayout = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDesktopHandoffMode"/>
    public string SearchDesktopHandoffMode { get => Search.SearchDesktopHandoffMode; set => Search.SearchDesktopHandoffMode = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDesktopShowHistory"/>
    public bool SearchDesktopShowHistory { get => Search.SearchDesktopShowHistory; set => Search.SearchDesktopShowHistory = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDesktopShowRecentOpened"/>
    public bool SearchDesktopShowRecentOpened { get => Search.SearchDesktopShowRecentOpened; set => Search.SearchDesktopShowRecentOpened = value; }

    /// <inheritdoc cref="SearchSettingsSlice.SearchDesktopPrivacyMask"/>
    public bool SearchDesktopPrivacyMask { get => Search.SearchDesktopPrivacyMask; set => Search.SearchDesktopPrivacyMask = value; }

    // ─── Cloud Backup (roadmap §10 — non-secret provider config only) ───

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupProvider"/>
    public string CloudBackupProvider { get => CloudBackup.CloudBackupProvider; set => CloudBackup.CloudBackupProvider = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupServerUrl"/>
    public string CloudBackupServerUrl { get => CloudBackup.CloudBackupServerUrl; set => CloudBackup.CloudBackupServerUrl = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupRemotePath"/>
    public string CloudBackupRemotePath { get => CloudBackup.CloudBackupRemotePath; set => CloudBackup.CloudBackupRemotePath = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupUsername"/>
    public string CloudBackupUsername { get => CloudBackup.CloudBackupUsername; set => CloudBackup.CloudBackupUsername = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupTodoDataEnabled"/>
    public bool CloudBackupTodoDataEnabled { get => CloudBackup.CloudBackupTodoDataEnabled; set => CloudBackup.CloudBackupTodoDataEnabled = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupQuickCaptureDataEnabled"/>
    public bool CloudBackupQuickCaptureDataEnabled { get => CloudBackup.CloudBackupQuickCaptureDataEnabled; set => CloudBackup.CloudBackupQuickCaptureDataEnabled = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupWidgetStyleEnabled"/>
    public bool CloudBackupWidgetStyleEnabled { get => CloudBackup.CloudBackupWidgetStyleEnabled; set => CloudBackup.CloudBackupWidgetStyleEnabled = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupCustomWidgetsEnabled"/>
    public bool CloudBackupCustomWidgetsEnabled { get => CloudBackup.CloudBackupCustomWidgetsEnabled; set => CloudBackup.CloudBackupCustomWidgetsEnabled = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupRetentionCount"/>
    public int CloudBackupRetentionCount { get => CloudBackup.CloudBackupRetentionCount; set => CloudBackup.CloudBackupRetentionCount = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupIntervalMinutes"/>
    public int CloudBackupIntervalMinutes { get => CloudBackup.CloudBackupIntervalMinutes; set => CloudBackup.CloudBackupIntervalMinutes = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupLastSuccessUtcTicks"/>
    public long CloudBackupLastSuccessUtcTicks { get => CloudBackup.CloudBackupLastSuccessUtcTicks; set => CloudBackup.CloudBackupLastSuccessUtcTicks = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupLastFailureUtcTicks"/>
    public long CloudBackupLastFailureUtcTicks { get => CloudBackup.CloudBackupLastFailureUtcTicks; set => CloudBackup.CloudBackupLastFailureUtcTicks = value; }

    /// <inheritdoc cref="CloudBackupSettingsSlice.CloudBackupLastUnverifiedUtcTicks"/>
    public long CloudBackupLastUnverifiedUtcTicks { get => CloudBackup.CloudBackupLastUnverifiedUtcTicks; set => CloudBackup.CloudBackupLastUnverifiedUtcTicks = value; }

    // ─── Clipboard Feature Widget ───────────────────────────────────

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardCaptureText"/>
    public bool ClipboardCaptureText { get => Clipboard.ClipboardCaptureText; set => Clipboard.ClipboardCaptureText = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardCaptureImages"/>
    public bool ClipboardCaptureImages { get => Clipboard.ClipboardCaptureImages; set => Clipboard.ClipboardCaptureImages = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardCaptureFiles"/>
    public bool ClipboardCaptureFiles { get => Clipboard.ClipboardCaptureFiles; set => Clipboard.ClipboardCaptureFiles = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardMaxImageSizeMb"/>
    public int ClipboardMaxImageSizeMb { get => Clipboard.ClipboardMaxImageSizeMb; set => Clipboard.ClipboardMaxImageSizeMb = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardMaxTextSizeMb"/>
    public int ClipboardMaxTextSizeMb { get => Clipboard.ClipboardMaxTextSizeMb; set => Clipboard.ClipboardMaxTextSizeMb = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardClickBehavior"/>
    public string ClipboardClickBehavior { get => Clipboard.ClipboardClickBehavior; set => Clipboard.ClipboardClickBehavior = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardDefaultPastePlainText"/>
    public bool ClipboardDefaultPastePlainText { get => Clipboard.ClipboardDefaultPastePlainText; set => Clipboard.ClipboardDefaultPastePlainText = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardMoveToTopOnReuse"/>
    public bool ClipboardMoveToTopOnReuse { get => Clipboard.ClipboardMoveToTopOnReuse; set => Clipboard.ClipboardMoveToTopOnReuse = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardViewMode"/>
    public string ClipboardViewMode { get => Clipboard.ClipboardViewMode; set => Clipboard.ClipboardViewMode = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardTabDisplayMode"/>
    public string ClipboardTabDisplayMode { get => Clipboard.ClipboardTabDisplayMode; set => Clipboard.ClipboardTabDisplayMode = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardTabLayout"/>
    public string ClipboardTabLayout { get => Clipboard.ClipboardTabLayout; set => Clipboard.ClipboardTabLayout = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardCardDensity"/>
    public string ClipboardCardDensity { get => Clipboard.ClipboardCardDensity; set => Clipboard.ClipboardCardDensity = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardShowSourceApp"/>
    public bool ClipboardShowSourceApp { get => Clipboard.ClipboardShowSourceApp; set => Clipboard.ClipboardShowSourceApp = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardIgnoreSystemPrivacyFormats"/>
    public bool ClipboardIgnoreSystemPrivacyFormats { get => Clipboard.ClipboardIgnoreSystemPrivacyFormats; set => Clipboard.ClipboardIgnoreSystemPrivacyFormats = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardSensitiveProtectionMode"/>
    public string ClipboardSensitiveProtectionMode { get => Clipboard.ClipboardSensitiveProtectionMode; set => Clipboard.ClipboardSensitiveProtectionMode = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardExcludedApps"/>
    public List<string> ClipboardExcludedApps { get => Clipboard.ClipboardExcludedApps; set => Clipboard.ClipboardExcludedApps = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardMaxItems"/>
    public int ClipboardMaxItems { get => Clipboard.ClipboardMaxItems; set => Clipboard.ClipboardMaxItems = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardRetentionDays"/>
    public int ClipboardRetentionDays { get => Clipboard.ClipboardRetentionDays; set => Clipboard.ClipboardRetentionDays = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardRecordingEnabled"/>
    public bool ClipboardRecordingEnabled { get => Clipboard.ClipboardRecordingEnabled; set => Clipboard.ClipboardRecordingEnabled = value; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClipboardStandaloneRecordingAllowed { get => Clipboard.ClipboardStandaloneRecordingAllowed; set => Clipboard.ClipboardStandaloneRecordingAllowed = value; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ClipboardIncludeInAutomaticBackup { get => Clipboard.ClipboardIncludeInAutomaticBackup; set => Clipboard.ClipboardIncludeInAutomaticBackup = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardRecordingPinnedByUser"/>
    public bool ClipboardRecordingPinnedByUser { get => Clipboard.ClipboardRecordingPinnedByUser; set => Clipboard.ClipboardRecordingPinnedByUser = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardHotkeyEnabled"/>
    public bool ClipboardHotkeyEnabled { get => Clipboard.ClipboardHotkeyEnabled; set => Clipboard.ClipboardHotkeyEnabled = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardHotkeyActivationKind"/>
    public HotkeyActivationKind ClipboardHotkeyActivationKind { get => Clipboard.ClipboardHotkeyActivationKind; set => Clipboard.ClipboardHotkeyActivationKind = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardHotkeyModifiers"/>
    public int ClipboardHotkeyModifiers { get => Clipboard.ClipboardHotkeyModifiers; set => Clipboard.ClipboardHotkeyModifiers = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardHotkeyKey"/>
    public int ClipboardHotkeyKey { get => Clipboard.ClipboardHotkeyKey; set => Clipboard.ClipboardHotkeyKey = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardPopupPlacementMode"/>
    public string ClipboardPopupPlacementMode { get => Clipboard.ClipboardPopupPlacementMode; set => Clipboard.ClipboardPopupPlacementMode = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardDoubleCopyAction"/>
    public string ClipboardDoubleCopyAction { get => Clipboard.ClipboardDoubleCopyAction; set => Clipboard.ClipboardDoubleCopyAction = value; }

    /// <inheritdoc cref="ClipboardSettingsSlice.ClipboardFetchUrlTitles"/>
    public bool ClipboardFetchUrlTitles { get => Clipboard.ClipboardFetchUrlTitles; set => Clipboard.ClipboardFetchUrlTitles = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.SyncMappedWidgetShortcuts"/>
    public bool SyncMappedWidgetShortcuts { get => FileWidget.SyncMappedWidgetShortcuts; set => FileWidget.SyncMappedWidgetShortcuts = value; }

    /// <inheritdoc cref="FileWidgetSettingsSlice.CustomWidgetExportRootPath"/>
    public string CustomWidgetExportRootPath { get => FileWidget.CustomWidgetExportRootPath; set => FileWidget.CustomWidgetExportRootPath = value; }

    /// <inheritdoc cref="CoreSettingsSlice.EnableShellContextMenu"/>
#if DESKBOX_STORE
    // A Direct preference or a cross-channel backup is not consent for this extension.
    [JsonPropertyName("storeShellContextMenuEnabled")]
#endif
    public bool EnableShellContextMenu { get => Core.EnableShellContextMenu; set => Core.EnableShellContextMenu = value; }
}
