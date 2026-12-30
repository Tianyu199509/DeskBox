using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Runtime.CompilerServices;
using DeskBox.Core.Persistence;
using DeskBox.Contracts;
using DeskBox.FileSafety;
using LayoutDensityPresetValues = DeskBox.Contracts.LayoutDensityPresetValues;
using DeskBox.Helpers;
using DeskBox.Models;

[assembly: InternalsVisibleTo("DeskBox.Tests")]

namespace DeskBox.Services;

internal enum DefaultPreferencePreservationReason
{
    UserChoice,
    SystemIntegration,
    UserData,
    Storage,
    RuntimeState
}

public enum SettingsLoadRecoveryState
{
    Primary,
    RecoveredFromBackup,
    DefaultsForMissingFile,
    DefaultsAfterFailure
}

public sealed record SettingsPersistenceFailure(
    string Operation,
    string Message,
    DateTimeOffset OccurredAt);

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    UseStringEnumConverter = true,
    WriteIndented = true)]
[JsonSerializable(typeof(AppSettings), TypeInfoPropertyName = "AppSettings")]
[JsonSerializable(typeof(WidgetLayoutSettingsSlice))]
[JsonSerializable(typeof(SettingsCompatibilityFields))]
[JsonSerializable(typeof(SettingsPresentationFields))]
[JsonSerializable(typeof(SettingsHostPreferences))]
[JsonSerializable(typeof(HostPreferenceVersions))]
[JsonSerializable(typeof(HostPreferenceStatus))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext
{
}

/// <summary>
/// Dimension tag for SettingsChanged notifications. Appearance-only saves
/// are fully applied to windows through the AppearancePreviewChanged channel,
/// so general subscribers can skip their redundant re-apply work.
/// </summary>
public enum SettingsChangeKind
{
    General = 0,
    Appearance = 1,
}

/// <summary>
/// Manages application settings persistence using JSON files stored in the application directory.
/// </summary>
public sealed partial class SettingsService
{
    public const double DefaultWidgetOpacity = Contracts.WidgetMaterialKinds.DefaultOpacity;
    public const double MinWidgetOpacity = 0.0;
    public const double MaxWidgetOpacity = 1.0;
    public const double DefaultWidgetMaterialIntensity = 0.65;
    public const double MinWidgetMaterialIntensity = 0.0;
    public const double MaxWidgetMaterialIntensity = 1.0;
    public const string WidgetMaterialTypeMica = Contracts.WidgetMaterialKinds.Mica;
    public const string WidgetMaterialTypeMicaAlt = Contracts.WidgetMaterialKinds.MicaAlt;
    public const string WidgetMaterialTypeAcrylic = Contracts.WidgetMaterialKinds.Acrylic;
    public const string WidgetMaterialTypeAcrylicBase = Contracts.WidgetMaterialKinds.AcrylicBase;
    public const string WidgetMaterialTypeSolid = Contracts.WidgetMaterialKinds.Solid;
    public const string WidgetBorderColorModeNeutral = Contracts.WidgetBorderKinds.ColorNeutral;
    public const string WidgetBorderColorModeAccent = Contracts.WidgetBorderKinds.ColorAccent;
    public const string WidgetBorderColorModeNone = Contracts.WidgetBorderKinds.ColorNone;
    public const string WidgetBorderStyleNone = Contracts.WidgetBorderKinds.StyleNone;
    public const string WidgetBorderStyleThin = Contracts.WidgetBorderKinds.StyleThin;
    public const string WidgetBorderStyleMedium = Contracts.WidgetBorderKinds.StyleMedium;
    public const string WidgetBorderStyleThick = Contracts.WidgetBorderKinds.StyleThick;
    public const string WidgetCornerPreferenceSquare = Contracts.WidgetCornerKinds.Square;
    public const string WidgetCornerPreferenceSmall = Contracts.WidgetCornerKinds.Small;
    public const string WidgetCornerPreferenceRound = Contracts.WidgetCornerKinds.Round;
    public const string WidgetCornerPreferenceLarge = Contracts.WidgetCornerKinds.Large;
    public const string WidgetAnimationEffectNone = Contracts.WidgetAnimationKinds.EffectNone;
    public const string WidgetAnimationEffectFade = Contracts.WidgetAnimationKinds.EffectFade;
    public const string WidgetAnimationEffectSlideRight = Contracts.WidgetAnimationKinds.EffectSlideRight;
    public const string WidgetAnimationEffectSlideLeft = Contracts.WidgetAnimationKinds.EffectSlideLeft;
    public const string WidgetAnimationEffectSlideUp = Contracts.WidgetAnimationKinds.EffectSlideUp;
    public const string WidgetAnimationEffectSlideDown = Contracts.WidgetAnimationKinds.EffectSlideDown;
    public const string WidgetAnimationEffectScaleFade = Contracts.WidgetAnimationKinds.EffectScaleFade;
    public const string WidgetAnimationEffectSlideFade = Contracts.WidgetAnimationKinds.EffectSlideFade;
    public const string WidgetAnimationEffectZoom = Contracts.WidgetAnimationKinds.EffectZoom;
    public const string WidgetAnimationEffectSlideUpFade = Contracts.WidgetAnimationKinds.EffectSlideUpFade;
    public const string WidgetAnimationEffectSlideDownFade = Contracts.WidgetAnimationKinds.EffectSlideDownFade;
    public const string WidgetAnimationEffectSlideLeftFade = Contracts.WidgetAnimationKinds.EffectSlideLeftFade;
    public const string WidgetAnimationEffectSlideRightFade = Contracts.WidgetAnimationKinds.EffectSlideRightFade;
    public const string WidgetAnimationEffectScaleSlide = Contracts.WidgetAnimationKinds.EffectScaleSlide;
    public const string WidgetAnimationEffectEdgeScale = Contracts.WidgetAnimationKinds.EffectEdgeScale;
    public const string WidgetAnimationEffectTilt = Contracts.WidgetAnimationKinds.EffectTilt;
    public const string WidgetAnimationEffectWipe = Contracts.WidgetAnimationKinds.EffectWipe;
    public const string WidgetAnimationEffectScreenEdgeSlide = Contracts.WidgetAnimationKinds.EffectScreenEdgeSlide;
    public const string WidgetAnimationSpeedVeryFast = Contracts.WidgetAnimationKinds.SpeedVeryFast;
    public const string WidgetAnimationSpeedFast = Contracts.WidgetAnimationKinds.SpeedFast;
    public const string WidgetAnimationSpeedStandard = Contracts.WidgetAnimationKinds.SpeedStandard;
    public const string WidgetAnimationSpeedRelaxed = Contracts.WidgetAnimationKinds.SpeedRelaxed;
    public const string WidgetAnimationSpeedSlow = Contracts.WidgetAnimationKinds.SpeedSlow;
    public const string WidgetAnimationSlideDirectionNone = Contracts.WidgetAnimationKinds.DirectionNone;
    public const string WidgetAnimationSlideDirectionAuto = Contracts.WidgetAnimationKinds.DirectionAuto;
    public const string WidgetAnimationSlideDirectionLeft = Contracts.WidgetAnimationKinds.DirectionLeft;
    public const string WidgetAnimationSlideDirectionRight = Contracts.WidgetAnimationKinds.DirectionRight;
    public const string WidgetAnimationSlideDirectionUp = Contracts.WidgetAnimationKinds.DirectionUp;
    public const string WidgetAnimationSlideDirectionDown = Contracts.WidgetAnimationKinds.DirectionDown;
    public const string WidgetAnimationEasingNone = Contracts.WidgetAnimationKinds.EasingNone;
    public const string WidgetAnimationEasingLight = Contracts.WidgetAnimationKinds.EasingLight;
    public const string WidgetAnimationEasingStandard = Contracts.WidgetAnimationKinds.EasingStandard;
    public const string WidgetAnimationEasingStrong = Contracts.WidgetAnimationKinds.EasingStrong;
    public const string WidgetAnimationEasingSpring = Contracts.WidgetAnimationKinds.EasingSpring;

    public static bool IsMicaMaterial(string? materialType) =>
        materialType is WidgetMaterialTypeMica or WidgetMaterialTypeMicaAlt;

    public static bool IsAcrylicMaterial(string? materialType) =>
        materialType is WidgetMaterialTypeAcrylic or WidgetMaterialTypeAcrylicBase;

    public static bool SupportsWidgetOpacity(string? materialType) =>
        Contracts.WidgetMaterialKinds.SupportsOpacity(materialType);

    public static bool SupportsMaterialIntensity(string? materialType) =>
        Contracts.WidgetMaterialKinds.SupportsMaterialIntensity(materialType);
    // Aliases of the contract-owned canonical values so the interaction
    // editor can build its option list without referencing the adapter.
    public const string WidgetLayerModeDynamic = Contracts.WidgetLayerModes.Dynamic;
    public const string WidgetLayerModeDesktopPinned = Contracts.WidgetLayerModes.DesktopPinned;
    public const string WidgetLayerModeQuickReveal = Contracts.WidgetLayerModes.QuickReveal;
    public const string DynamicClickRaiseScopeSingle = Contracts.DynamicClickRaiseScopes.Single;
    public const string DynamicClickRaiseScopeCurrentDisplay = Contracts.DynamicClickRaiseScopes.CurrentDisplay;
    public const string DynamicClickRaiseScopeAllDisplays = Contracts.DynamicClickRaiseScopes.AllDisplays;
    public const string DynamicClickRaiseScopeGroup = Contracts.DynamicClickRaiseScopes.Group;
    public const string WidgetChromeModeStandard = WidgetChromeModeNames.Standard;
    public const string WidgetChromeModeCompact = WidgetChromeModeNames.Compact;
    public const string WidgetChromeModeOverlay = WidgetChromeModeNames.Overlay;
    public const string WidgetChromeModeHidden = WidgetChromeModeNames.Hidden;
    public const string WidgetCollapseBehaviorExpanded = WidgetCollapseBehaviorNames.Expanded;
    public const string WidgetCollapseBehaviorClick = WidgetCollapseBehaviorNames.Click;
    public const string WidgetCollapseBehaviorSmart = WidgetCollapseBehaviorNames.Smart;
    public const string WidgetCollapseBehaviorManual = WidgetCollapseBehaviorClick;
    public const string WidgetCollapseBehaviorAuto = WidgetCollapseBehaviorSmart;
    public const string WidgetCompactWidthModeAligned = CapsuleOptionKinds.WidthModeAligned;
    public const string WidgetCompactWidthModeIndependent = CapsuleOptionKinds.WidthModeIndependent;
    public const string WidgetCompactExpansionDirectionAuto = CapsuleOptionKinds.ExpansionDirectionAuto;
    public const string WidgetCompactExpansionDirectionDown = CapsuleOptionKinds.ExpansionDirectionDown;
    public const string WidgetCompactExpansionDirectionUp = CapsuleOptionKinds.ExpansionDirectionUp;
    public const string WidgetCapsuleArrangementFree = CapsuleOptionKinds.ArrangementFree;
    public const string WidgetCapsuleArrangementBar = CapsuleOptionKinds.ArrangementBar;
    // Legacy top-level values retained for settings migration.
    public const string WidgetCapsuleArrangementHorizontal = CapsuleOptionKinds.ArrangementHorizontal;
    public const string WidgetCapsuleArrangementVertical = CapsuleOptionKinds.ArrangementVertical;
    public const string WidgetCapsuleBarPlacementFloating = CapsuleOptionKinds.BarPlacementFloating;
    public const string WidgetCapsuleBarPlacementTop = CapsuleOptionKinds.BarPlacementTop;
    public const string WidgetCapsuleBarPlacementBottom = CapsuleOptionKinds.BarPlacementBottom;
    public const string WidgetCapsuleBarPlacementLeft = CapsuleOptionKinds.BarPlacementLeft;
    public const string WidgetCapsuleBarPlacementRight = CapsuleOptionKinds.BarPlacementRight;
    public const string WidgetCapsuleBarDirectionAuto = CapsuleOptionKinds.BarDirectionAuto;
    public const string WidgetCapsuleBarDirectionHorizontal = CapsuleOptionKinds.BarDirectionHorizontal;
    public const string WidgetCapsuleBarDirectionVertical = CapsuleOptionKinds.BarDirectionVertical;
    public const double DefaultWidgetCapsuleBarSpacing = CapsuleOptionKinds.DefaultBarSpacing;
    public const double MinWidgetCapsuleBarSpacing = CapsuleOptionKinds.MinBarSpacing;
    public const double MaxWidgetCapsuleBarSpacing = CapsuleOptionKinds.MaxBarSpacing;
    public const double DefaultWidgetSnapSpacing = 5;
    public const double MinWidgetSnapSpacing = 0;
    public const double MaxWidgetSnapSpacing = 32;
    public const string WidgetCollapsedStyleMinimal = "Minimal";
    public const string WidgetCollapsedStyleSummary = "Summary";
    public const string WidgetCollapsedStyleSmart = "Smart";
    public const string WidgetCollapsedStylePill = "Pill";
    public const string WidgetCompactContentModeMinimal = CapsuleOptionKinds.ContentModeMinimal;
    public const string WidgetCompactContentModeSummary = CapsuleOptionKinds.ContentModeSummary;
    public const string WidgetCompactContentModeSmart = CapsuleOptionKinds.ContentModeSmart;
    public const int CurrentWidgetCompactSettingsVersion = 2;
    public const string WidgetCompactAnimationSmooth = CapsuleOptionKinds.AnimationSmooth;
    public const string WidgetCompactAnimationSlow = CapsuleOptionKinds.AnimationSlow;
    public const string WidgetCompactAnimationSnappy = CapsuleOptionKinds.AnimationSnappy;
    public const string WidgetCompactAnimationCustom = CapsuleOptionKinds.AnimationCustom;
    public const string WidgetCompactAnimationNone = CapsuleOptionKinds.AnimationNone;
    public const string WidgetCompactMediaCornerFollowWidget = "FollowWidget";
    public const string WidgetCompactMediaCornerSquare = "Square";
    public const string WidgetCompactMediaCornerSmall = "Small";
    public const string WidgetCompactMediaCornerRound = "Round";
    public const int DefaultWidgetCompactAnimationDurationMs = CapsuleOptionKinds.DefaultAnimationDurationMs;
    public const int SlowWidgetCompactAnimationDurationMs = CapsuleOptionKinds.SlowAnimationDurationMs;
    public const int SnappyWidgetCompactAnimationDurationMs = CapsuleOptionKinds.SnappyAnimationDurationMs;
    public const int MinWidgetCompactAnimationDurationMs = CapsuleOptionKinds.MinAnimationDurationMs;
    public const int MaxWidgetCompactAnimationDurationMs = CapsuleOptionKinds.MaxAnimationDurationMs;
    public const int DefaultWidgetCompactExpandDelayMs = CapsuleOptionKinds.DefaultExpandDelayMs;
    public const int MinWidgetCompactExpandDelayMs = CapsuleOptionKinds.MinExpandDelayMs;
    public const int MaxWidgetCompactExpandDelayMs = CapsuleOptionKinds.MaxExpandDelayMs;
    public const int DefaultWidgetCompactCollapseDelayMs = CapsuleOptionKinds.DefaultCollapseDelayMs;
    public const int MinWidgetCompactCollapseDelayMs = CapsuleOptionKinds.MinCollapseDelayMs;
    public const int MaxWidgetCompactCollapseDelayMs = CapsuleOptionKinds.MaxCollapseDelayMs;
    public const string WidgetCompactHoverResponseSensitive = CapsuleOptionKinds.HoverResponseSensitive;
    public const string WidgetCompactHoverResponseBalanced = CapsuleOptionKinds.HoverResponseBalanced;
    public const string WidgetCompactHoverResponsePreventAccidental = CapsuleOptionKinds.HoverResponsePreventAccidental;
    public const string WidgetCompactHoverResponseCustom = CapsuleOptionKinds.HoverResponseCustom;
    public const int SensitiveWidgetCompactExpandDelayMs = CapsuleOptionKinds.SensitiveExpandDelayMs;
    public const int SensitiveWidgetCompactCollapseDelayMs = CapsuleOptionKinds.SensitiveCollapseDelayMs;
    public const int PreventAccidentalWidgetCompactExpandDelayMs = CapsuleOptionKinds.PreventAccidentalExpandDelayMs;
    public const int PreventAccidentalWidgetCompactCollapseDelayMs = CapsuleOptionKinds.PreventAccidentalCollapseDelayMs;
    public const string WidgetTitleIconModeFilledMono = WidgetTitleIconModeNames.FilledMono;
    public const string WidgetTitleIconModeLineMono = WidgetTitleIconModeNames.LineMono;
    public const string WidgetTitleIconModeColor = WidgetTitleIconModeNames.Color;
    public const string WidgetTitleIconModeHidden = WidgetTitleIconModeNames.Hidden;
    public const string WidgetTitleIconModeTextLabel = WidgetTitleIconModeNames.TextLabel;
    public const string WidgetHoverActionLockPosition = "LockPosition";
    public const string WidgetHoverActionLockSize = "LockSize";
    public const string WidgetHoverActionAdd = "Add";
    public const string WidgetHoverActionMore = "More";
    public const string WidgetHoverActionDelete = "Delete";
    public const string DefaultWidgetHoverButtonActions =
        WidgetHoverActionAdd + "," + WidgetHoverActionMore;
    public static IReadOnlyList<string> SupportedWidgetHoverButtonActions { get; } =
        Array.AsReadOnly(new string[]
        {
            WidgetHoverActionLockPosition,
            WidgetHoverActionLockSize,
            WidgetHoverActionAdd,
            WidgetHoverActionMore,
            WidgetHoverActionDelete
        });
    public const string ManagedDropActionMove = Contracts.ManagedDropActions.Move;
    public const string ManagedDropActionCopy = Contracts.ManagedDropActions.Copy;
    public const string ManagedDropActionFollowWindows = Contracts.ManagedDropActions.FollowWindows;
    public const string ManagedDragOutActionMove = Contracts.ManagedDropActions.Move;
    public const string ManagedDragOutActionCopy = Contracts.ManagedDropActions.Copy;
    public const string ManagedDragOutActionFollowWindows = Contracts.ManagedDropActions.FollowWindows;

    // Canonical attachment storage modes live in Contracts
    // (AttachmentStorageModes, batch 50); these historical constants are
    // aliases so existing consumers keep compiling unchanged.
    public const string AttachmentStorageModeLink = Contracts.AttachmentStorageModes.Link;
    public const string AttachmentStorageModeCopy = Contracts.AttachmentStorageModes.Copy;
    // Canonical file-stack option values and caps live in Contracts
    // (FileStackOptionKinds, batch 45); these historical constants are
    // aliases so existing consumers keep compiling unchanged.
    public const string FileStackGroupByKind = FileStackOptionKinds.GroupByKind;
    public const string FileStackGroupByDateAdded = FileStackOptionKinds.GroupByDateAdded;
    // Legacy value used by the first Stack preview build.
    public const string FileStackGroupByDateCreated = FileStackOptionKinds.GroupByDateCreated;
    public const string FileStackGroupByDateModified = FileStackOptionKinds.GroupByDateModified;
    public const string FileStackGroupByCustom = FileStackOptionKinds.GroupByCustom;
    public const int DefaultFileStackThreshold = FileStackOptionKinds.DefaultThreshold;
    public const string FileStackOrderByWidget = FileStackOptionKinds.OrderByWidget;
    public const string FileStackOrderByName = FileStackOptionKinds.OrderByName;
    public const string FileStackOrderByDateAdded = FileStackOptionKinds.OrderByDateAdded;
    public const string FileStackOrderByDateModified = FileStackOptionKinds.OrderByDateModified;
    public const string FileStackOpenModeInline = FileStackOptionKinds.OpenModeInline;
    public const string FileStackOpenModePopover = FileStackOptionKinds.OpenModePopover;
    public const string FileStackPopoverLayoutAdaptive = FileStackOptionKinds.PopoverLayoutAdaptive;
    public const string FileStackPopoverLayoutGrid3 = FileStackOptionKinds.PopoverLayoutGrid3;
    public const string FileStackPopoverLayoutGrid5 = FileStackOptionKinds.PopoverLayoutGrid5;
    public const string FileStackPopoverStyleFollowMaterial = FileStackOptionKinds.PopoverStyleFollowMaterial;
    public const string FileStackPopoverStyleNeutral = FileStackOptionKinds.PopoverStyleNeutral;
    public const string FileStackUnmatchedKeepLoose = FileStackOptionKinds.UnmatchedKeepLoose;
    public const string FileStackUnmatchedOther = FileStackOptionKinds.UnmatchedOther;
    public const int MaxFileStackCustomRules = FileStackOptionKinds.MaxCustomRules;
    public const int MaxFileStackExtensionsPerRule = FileStackOptionKinds.MaxExtensionsPerRule;
    public const int DefaultQuickCaptureItemPreviewLineCount = 3;
    public const int DefaultTodoItemPreviewLineCount = TodoOptionKinds.DefaultItemPreviewLineCount;
    public const int MinItemPreviewLineCount = QuickCaptureOptionKinds.MinItemPreviewLineCount;
    public const int MaxItemPreviewLineCount = QuickCaptureOptionKinds.MaxItemPreviewLineCount;
    public const string EditorEnterBehaviorCtrlEnterSaves = QuickCaptureOptionKinds.EnterBehaviorCtrlEnterSaves;
    public const string EditorEnterBehaviorEnterSaves = QuickCaptureOptionKinds.EnterBehaviorEnterSaves;
    public const string LanguageSystem = "System";
    public const string LanguageChinese = "zh-CN";
    public const string LanguageChineseTraditional = "zh-TW";
    public const string LanguageEnglish = "en-US";
    public const string LanguageJapanese = "ja-JP";
    public const string LanguageGerman = "de-DE";
    public const string LanguagePortuguese = "pt-BR";
    public const string LanguageHindi = "hi-IN";
    public const string LanguageSpanish = "es-ES";
    public const string LanguageFrench = "fr-FR";
    public const string LanguageArabic = "ar-SA";
    public const string LanguageBengali = "bn-BD";
    public const string LanguageRussian = "ru-RU";
    public const string LanguageKorean = "ko-KR";
    public const string LanguageTurkish = "tr-TR";
    public const double DefaultWidgetWidth = 280;
    public const double DefaultWidgetHeight = 400;
    public const bool DefaultGlobalHotkeyEnabled = true;
    public const Models.HotkeyActivationKind DefaultGlobalHotkeyActivationKind =
        Models.HotkeyActivationKind.Chord;
    public const int DefaultGlobalHotkeyModifiers = (int)Models.HotkeyModifierKeys.None;
    public const int DefaultGlobalHotkeyKey = (int)Windows.System.VirtualKey.F7;
    // The preferred minimum every expanded-widget gate clamps to (the
    // interactive resize floor, restore/sanitize clamps, and the default
    // size range). Must stay above WidgetElasticLayout's 20-dip absolute
    // floor so the elastic projection never fights the gates. Halved from
    // 50 on 2026-10-20 so expanded widgets can be shrunk further.
    public const double MinWidgetWidth = 25;
    public const double MinWidgetHeight = 25;
    public const double DefaultIconSize = 30;
    public const double MinIconSize = 24;
    public const double MaxIconSize = 96;
    public const double DefaultTextSize = 11.5;
    public const double MinTextSize = QuickCaptureOptionKinds.MinTextSize;
    public const double MaxTextSize = QuickCaptureOptionKinds.MaxTextSize;
    public const double DefaultLayoutDensityScale = 0.56;
    public const double MinLayoutDensityScale = 0.0;
    public const double MaxLayoutDensityScale = 1.0;
    public const double DefaultHorizontalSpacingScale = 0.40;
    public const double DefaultVerticalSpacingScale = 0.60;
    public const double DefaultFileNameWidthScale = 0.36;
    public const int HiddenFileNameLineCount = Contracts.LayoutDensityKinds.HiddenFileNameLineCount;
    public const int DefaultFileNameLineCount = Contracts.LayoutDensityKinds.DefaultFileNameLineCount;
    public const int MinFileNameLineCount = Contracts.LayoutDensityKinds.MinFileNameLineCount;
    public const int MaxFileNameLineCount = Contracts.LayoutDensityKinds.MaxFileNameLineCount;
    public const double MinSpacingScale = 0.0;
    public const double MaxSpacingScale = 1.0;
    public const string LayoutDensityCompact = Contracts.LayoutDensityKinds.Compact;
    public const string LayoutDensityStandard = Contracts.LayoutDensityKinds.Standard;
    public const string LayoutDensityRelaxed = Contracts.LayoutDensityKinds.Relaxed;
    public const string LayoutDensityCustom = Contracts.LayoutDensityKinds.Custom;
    // Aliases of the contract-owned canonical values so the feature editor
    // can build its option list without referencing the settings adapter.
    public const string MusicDisplayModeAuto = Contracts.MusicDisplayModes.Auto;
    public const string MusicDisplayModeCover = Contracts.MusicDisplayModes.Cover;
    public const string MusicDisplayModeControls = Contracts.MusicDisplayModes.Controls;
    public const string MusicDisplayModeRecordVertical = Contracts.MusicDisplayModes.RecordVertical;
    public const string MusicDisplayModeRecordHorizontal = Contracts.MusicDisplayModes.RecordHorizontal;
    public const string MusicSpectrumStyleAuto = Contracts.MusicSpectrumStyles.Auto;
    public const string MusicSpectrumStyleOff = Contracts.MusicSpectrumStyles.Off;
    public const string MusicSpectrumStyleSymmetricWave = Contracts.MusicSpectrumStyles.SymmetricWave;
    public const string MusicSpectrumStyleWaveformScrub = Contracts.MusicSpectrumStyles.WaveformScrub;
    public const string MusicSpectrumStylePeakHoldBars = Contracts.MusicSpectrumStyles.PeakHoldBars;
    public const string MusicSpectrumStyleAuroraSilk = Contracts.MusicSpectrumStyles.AuroraSilk;
    public const string MusicSpectrumStyleMatrixLed = Contracts.MusicSpectrumStyles.MatrixLed;
    public const string MusicSpectrumStyleVinylRadialHalo = Contracts.MusicSpectrumStyles.VinylRadialHalo;
    public const int MaxRecentOrganizationHistoryCount = 24;
    public const string TodoNewTaskPositionTop = TodoOptionKinds.NewTaskPositionTop;
    public const string TodoNewTaskPositionBottom = TodoOptionKinds.NewTaskPositionBottom;
    public const string TodoDefaultFilterAll = TodoOptionKinds.DefaultFilterAll;
    public const string TodoDefaultFilterActive = TodoOptionKinds.DefaultFilterActive;
    public const string TodoDefaultFilterToday = TodoOptionKinds.DefaultFilterToday;
    public const string TodoDefaultFilterOverdue = TodoOptionKinds.DefaultFilterOverdue;
    public const string TodoDefaultFilterThisWeek = TodoOptionKinds.DefaultFilterThisWeek;
    public const string TodoDefaultFilterThisMonth = TodoOptionKinds.DefaultFilterThisMonth;
    public const string TodoDefaultFilterImportant = TodoOptionKinds.DefaultFilterImportant;
    public const string TodoDefaultFilterCompleted = TodoOptionKinds.DefaultFilterCompleted;
    public const string TodoLayoutModeAuto = TodoOptionKinds.LayoutModeAuto;
    public const string TodoLayoutModeSinglePane = TodoOptionKinds.LayoutModeSinglePane;
    public const string TodoLayoutModeDualPane = TodoOptionKinds.LayoutModeDualPane;
    public const int DefaultTodoReminderOffsetMinutes = TodoOptionKinds.DefaultReminderOffsetMinutes;
    public const int MinTodoReminderOffsetMinutes = TodoOptionKinds.MinReminderOffsetMinutes;
    public const int MaxTodoReminderOffsetMinutes = TodoOptionKinds.MaxReminderOffsetMinutes;
    public const int DefaultTodoAllDayReminderTimeMinutes = TodoOptionKinds.DefaultAllDayReminderTimeMinutes;
    public const int MinTodoAllDayReminderTimeMinutes = TodoOptionKinds.MinAllDayReminderTimeMinutes;
    public const int MaxTodoAllDayReminderTimeMinutes = TodoOptionKinds.MaxAllDayReminderTimeMinutes;
    public const string QuickCaptureDefaultViewRecords = QuickCaptureOptionKinds.DefaultViewRecords;
    public const string QuickCaptureDefaultViewPinned = QuickCaptureOptionKinds.DefaultViewPinned;
    public const string QuickCaptureDefaultViewRecent = QuickCaptureOptionKinds.DefaultViewRecent;
    public const string QuickCaptureFormatMarkdown = QuickCaptureOptionKinds.FormatMarkdown;
    public const string QuickCaptureFormatPlainText = QuickCaptureOptionKinds.FormatPlainText;
    public const string QuickCaptureWideLayoutAuto = QuickCaptureOptionKinds.WideLayoutAuto;
    public const string QuickCaptureWideLayoutSinglePane = QuickCaptureOptionKinds.WideLayoutSinglePane;
    public const string QuickCaptureWideLayoutDualPane = QuickCaptureOptionKinds.WideLayoutDualPane;
    public const string QuickCaptureWideOpenReading = QuickCaptureOptionKinds.WideOpenReading;
    public const string QuickCaptureWideOpenEditing = QuickCaptureOptionKinds.WideOpenEditing;
    public const string WidgetTabStylePivot = QuickCaptureOptionKinds.TabStylePivot;
    public const string WidgetTabStyleButton = QuickCaptureOptionKinds.TabStyleButton;
public const string WeatherTemperatureUnitCelsius = WeatherOptionKinds.TemperatureUnitCelsius;
public const string WeatherTemperatureUnitFahrenheit = WeatherOptionKinds.TemperatureUnitFahrenheit;
public const string WeatherWindSpeedUnitKmh = WeatherOptionKinds.WindSpeedUnitKmh;
public const string WeatherWindSpeedUnitMs = WeatherOptionKinds.WindSpeedUnitMs;
public const string WeatherWindSpeedUnitMph = WeatherOptionKinds.WindSpeedUnitMph;
public const string WeatherDefaultViewToday = WeatherOptionKinds.DefaultViewToday;
public const string WeatherDefaultViewWeek = WeatherOptionKinds.DefaultViewWeek;
public const string WeatherSkinStandard = WeatherOptionKinds.SkinStandard;
public const string WeatherSkinRich = WeatherOptionKinds.SkinRich;
public const string WeatherIconStyleDeskBox = WeatherOptionKinds.IconStyleDeskBox;
public const string WeatherIconStyleFlat = WeatherOptionKinds.IconStyleFlat;
public const string WeatherIconStyleLine = WeatherOptionKinds.IconStyleLine;
public const string WeatherIconStyleFluent = WeatherOptionKinds.IconStyleFluent;
public const string WeatherDataSourceMsn = WeatherOptionKinds.DataSourceMsn;
public const string WeatherDataSourceOpenMeteo = WeatherOptionKinds.DataSourceOpenMeteo;
public const int WeatherRefreshMinMinutes = WeatherOptionKinds.RefreshMinMinutes;
public const int WeatherRefreshMaxMinutes = WeatherOptionKinds.RefreshMaxMinutes;
public const int DefaultSearchMaxResults = 100;

    internal static IReadOnlyDictionary<string, DefaultPreferencePreservationReason>
        DefaultPreferencePreservationPolicy { get; } =
            new Dictionary<string, DefaultPreferencePreservationReason>(StringComparer.Ordinal)
            {
                [nameof(AppSettings.Language)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.AutoStart)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.AutoStartDefaultApplied)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.AutoStartPreference)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.AutoStartMode)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.FeatureWidgetEnabledStates)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.QuickCaptureEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.TodoEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.Widgets)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.WidgetGroups)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.WidgetTopologyLayouts)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.ActiveWidgetTopologyKey)] = DefaultPreferencePreservationReason.RuntimeState,
                // Device-local monitor identity; the screen it names may not
                // exist on the machine "reset defaults" runs on.
                [nameof(AppSettings.WidgetDefaultBoundScreenId)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.WidgetNewPlacementTarget)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.WidgetDisplayDisconnectBehavior)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.WidgetDisplayScalingMode)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.AdaptiveDisplayLayout)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.WidgetCapsuleBarOrder)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.WidgetCapsuleFreePlacements)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.DeletedWidgetIds)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.RecentOrganizationHistory)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.DesktopOrganizationRules)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.DesktopAutoOrganizationEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.DesktopAutoOrganizePersonal)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.DesktopAutoOrganizePublicShortcuts)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.DesktopPublicShortcutsBaselineUtc)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.DesktopAutoOrganizationDelaySeconds)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.DesktopAutoOrganizationBaselineUtc)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.DesktopShortcutAutoUpdateEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.DesktopShortcutAutoUpdateBaselineUtc)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.ClipboardExcludedApps)] = DefaultPreferencePreservationReason.UserData,
                [nameof(AppSettings.DefaultManagedStorageRootPath)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.AutomaticBackupDirectory)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.MusicAutoLyricsFolders)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.MusicIgnoredLyricsFolders)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.MusicLocalLyricsFolder)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.SearchEverythingExecutablePath)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.CloudBackupProvider)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupServerUrl)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.CloudBackupRemotePath)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.CloudBackupUsername)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupTodoDataEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupQuickCaptureDataEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupWidgetStyleEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupCustomWidgetsEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CloudBackupLastSuccessUtcTicks)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.CloudBackupLastFailureUtcTicks)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.CloudBackupLastUnverifiedUtcTicks)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.ManagedStorageDesktopShortcutEnabled)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.ManagedStorageDesktopShortcutPath)] = DefaultPreferencePreservationReason.SystemIntegration,
                [nameof(AppSettings.SyncMappedWidgetShortcuts)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.CustomWidgetExportRootPath)] = DefaultPreferencePreservationReason.Storage,
                [nameof(AppSettings.HasCompletedOnboarding)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.OnboardingStepIndex)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.CompletedOnboardingVersion)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.HasResolvedInitialFileWidgetSetup)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.FullyElevatedNoticeAcknowledgedUtcTicks)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.LastQuickCaptureFileWidgetId)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.LastUpdateCheckAt)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.ShowReleaseNotesAfterUpdate)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.LastRunVersion)] = DefaultPreferencePreservationReason.RuntimeState,
                [nameof(AppSettings.AutoDownloadUpdates)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.AutoSwitchUpdateRoute)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.ShowUpdateToastNotification)] = DefaultPreferencePreservationReason.UserChoice,
                [nameof(AppSettings.SchemaVersion)] = DefaultPreferencePreservationReason.RuntimeState
            };

    private readonly string _settingsPath;
    private AppSettings _settings = new();
    private AppSettings? _prePreviewSettings;

    /// <summary>
    /// True once the in-memory widget list is the merged layout truth (or a
    /// directly constructed settings graph), so the organizer normalize may
    /// judge rule targets against it. False while a load sits between its
    /// pre-merge normalize pass and the widget-layout merge — including the
    /// unlocked layout-await window — and after a non-authoritative layout
    /// failure, where the widget list is untrusted and must not drive
    /// rule-deletion decisions.
    /// </summary>
    private bool _widgetLayoutMerged = true;
    // Set at load when the on-disk settings.json carries a schema version
    // from a newer build; every save is refused for the session.
    private bool _settingsSchemaNewerThanBuild;

    private readonly object _lock = new();

    // The settings.json / widget-layout.json commit pair is protected by a
    // per-data-directory gate shared with coherent-snapshot readers:
    // DeskBoxDataBackupService takes the same gate while copying the pair
    // into a backup, and two service instances pointed at one directory
    // serialize instead of racing the same files.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_fileWriteLocks =
        new(StringComparer.OrdinalIgnoreCase);

    internal static SemaphoreSlim FileWriteLockFor(string dataDirectory) =>
        s_fileWriteLocks.GetOrAdd(
            Path.GetFullPath(dataDirectory).TrimEnd(
                Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            static _ => new SemaphoreSlim(1, 1));

    private SemaphoreSlim FileWriteLock =>
        FileWriteLockFor(Path.GetDirectoryName(_settingsPath)!);
    private readonly object _debounceLock = new();
    private CancellationTokenSource? _debounceCts;
    private CancellationTokenSource? _appearancePreviewCts;
    private long _debounceGeneration;
    private long _reloadGeneration;
    private int _hasPendingSave;

    public event Action? SettingsChanged;
    public event Action? AppearancePreviewChanged;
    public event Action<SettingsPersistenceFailure>? PersistenceFailed;
    public event Action? PersistenceSucceeded;

    /// <summary>
    /// Raised after a locally-committed save (batch 3a): carries the commit
    /// id so the settings-host bridge can push a reload notice that the
    /// receiving side can match against its own outbound commits.
    /// </summary>
    public event Action<long>? LocalPersistCompleted;

    /// <summary>
    /// Raised after a locally-committed save that included a widget-layout
    /// commit (batch R2): the authoritative layout slice changed on disk, so
    /// the settings-host bridge pushes it to the host's mirror.
    /// </summary>
    public event Action? LayoutPersistCompleted;

    /// <summary>
    /// Raised after an external snapshot was applied and broadcast (before =
    /// the pre-apply in-memory state, after = the applied state), so the
    /// host can run diff-driven appliers for fields without subscribers.
    /// </summary>
    public event Action<AppSettings, AppSettings>? ExternalSnapshotApplied;

    /// <summary>
    /// Dimension of the most recent SettingsChanged notification. Subscribers
    /// whose work is fully covered by the appearance preview channel can skip
    /// the redundant re-apply when this is <see cref="SettingsChangeKind.Appearance"/>.
    /// Read it at handler entry — before any dispatcher enqueue — because a
    /// deferred read may observe a newer notification.
    /// </summary>
    public SettingsChangeKind LastNotifiedChangeKind { get; private set; } =
        SettingsChangeKind.General;

    public SettingsLoadRecoveryState LastLoadRecoveryState { get; private set; } =
        SettingsLoadRecoveryState.DefaultsForMissingFile;

    public SettingsPersistenceFailure? LastPersistenceFailure { get; private set; }

    public bool HasPendingSave => Volatile.Read(ref _hasPendingSave) != 0;

    internal string DataDirectoryPath => Path.GetDirectoryName(_settingsPath)!;

    public AppSettings Settings
    {
        get { lock (_lock) return _settings; }
    }

    /// <summary>
    /// Restores user preference defaults without touching user data, widget instances, or storage paths.
    /// </summary>
    public static void ApplyDefaultPreferences(AppSettings settings)
    {
        settings.Theme = "System";
        settings.TrayIconStyle = "Colorful";
        settings.AccentColorMode = "System";
        settings.PerformanceMode = PerformanceSettingsPolicy.DefaultMode;
        settings.HiddenCacheCleanupDelaySeconds = PerformanceSettingsPolicy.DefaultHiddenCacheCleanupDelaySeconds;
        settings.HiddenCacheCleanupScope = PerformanceSettingsPolicy.DefaultHiddenCacheCleanupScope;
        settings.VisibleIdleCacheCleanupDelaySeconds = PerformanceSettingsPolicy.DefaultVisibleIdleCacheCleanupDelaySeconds;
        settings.TransientWindowReleaseDelaySeconds = PerformanceSettingsPolicy.DefaultTransientWindowReleaseDelaySeconds;
        settings.IdleWorkingSetTrimEnabled = PerformanceSettingsPolicy.DefaultIdleWorkingSetTrimEnabled;
        settings.Performance.IdleWorkingSetTrimDelaySeconds = PerformanceSettingsPolicy.DefaultIdleWorkingSetTrimDelaySeconds;
        settings.ImmediateHiddenWorkingSetTrimEnabled = PerformanceSettingsPolicy.DefaultImmediateHiddenWorkingSetTrimEnabled;
        settings.Performance.QuiescenceWorkingSetTrimEnabled = PerformanceSettingsPolicy.DefaultQuiescenceWorkingSetTrimEnabled;
        settings.PerformanceCacheBudget = PerformanceSettingsPolicy.DefaultCacheBudget;
        settings.EnableContinuousDecorativeAnimations = PerformanceSettingsPolicy.DefaultContinuousDecorativeAnimationsEnabled;
        settings.EnableTextMarqueeAnimations = PerformanceSettingsPolicy.DefaultTextMarqueeAnimationsEnabled;
        settings.EnableVinylRotationAnimations = PerformanceSettingsPolicy.DefaultVinylRotationAnimationsEnabled;
        settings.EnableGlanceImageAutoRotation = PerformanceSettingsPolicy.DefaultGlanceImageAutoRotationEnabled;
        settings.EnableCompactAmbientAnimations = PerformanceSettingsPolicy.DefaultCompactAmbientAnimationsEnabled;
        settings.Performance.KeepCapsuleContentWarm = PerformanceSettingsPolicy.DefaultKeepCapsuleContentWarm;
        settings.DefaultWidgetWidth = DefaultWidgetWidth;
        settings.DefaultWidgetHeight = DefaultWidgetHeight;
        settings.WidgetCornerPreference = WidgetCornerPreferenceRound;
        settings.WidgetMaterialType = WidgetMaterialTypeMica;
        settings.WidgetMaterialIntensity = DefaultWidgetMaterialIntensity;
        settings.WidgetForegroundMode = WidgetForegroundSettings.ModeFollowTheme;
        settings.WidgetForegroundColor = WidgetForegroundSettings.DefaultCustomColorHex;
        settings.WidgetBorderColorMode = WidgetBorderColorModeNeutral;
        settings.WidgetBorderStyle = WidgetBorderStyleThin;
        // Schema-v10 background fields reset through the slice so the
        // facade-access ratchet stays untouched.
        WidgetShellSettingsSlice backgroundShell = settings.WidgetShell;
        backgroundShell.WidgetMicaSource = null;
        backgroundShell.WidgetBackgroundMode = null;
        backgroundShell.WidgetBackgroundUnifiedImage = null;
        backgroundShell.WidgetBackgroundPanoramaImage = null;
        backgroundShell.WidgetBackgroundDim = null;
        backgroundShell.WidgetBackgroundImageTransparency = 0;
        backgroundShell.WidgetBackgroundUnifiedFit = null;
        backgroundShell.WidgetTextShadowEnabled = false;
        backgroundShell.WidgetAnimationEffect = WidgetAnimationEffectScreenEdgeSlide;
        backgroundShell.WidgetAnimationSpeed = WidgetAnimationSpeedRelaxed;
        backgroundShell.WidgetAnimationSlideDirection = WidgetAnimationSlideDirectionRight;
        backgroundShell.WidgetAnimationEasingIntensity = WidgetAnimationEasingStandard;
        backgroundShell.WidgetAnimationStaggerEnabled = false;
        settings.WidgetLayerMode = WidgetLayerModeDynamic;
        settings.WidgetShell.DynamicClickRaiseScope = DynamicClickRaiseScopeCurrentDisplay;
        settings.KeepWidgetsVisibleOnShowDesktop = true;
        settings.DisplayWidgetChromeMode = WidgetChromeModeOverlay;
        settings.InteractiveWidgetChromeMode = WidgetChromeModeStandard;
        settings.WidgetCollapseBehavior = WidgetCollapseBehaviorExpanded;
        settings.WidgetGroupDefaultNavigationStyle =
            WidgetGroupNavigationStyles.Tabs;
        settings.WidgetGroupDefaultTitleDisplayMode =
            WidgetGroupTitleDisplayModes.IconAndText;
        settings.WidgetLayout.WidgetGroupStackOptions = default;
        settings.WidgetGroupWheelSwitchEnabled = true;
        settings.WidgetGroupHoverSwitchEnabled = false;
        // Reset through the slice so the facade-access ratchet stays untouched.
        settings.WidgetLayout.WidgetGroupSwitchAnimationStyle =
            WidgetGroupSwitchAnimationStyles.Auto;
        settings.WidgetGroupsEnabled = true;
        settings.LegacyWidgetCapsuleModeEnabled = null;
        settings.WidgetCompactWidthMode = WidgetCompactWidthModeAligned;
        settings.WidgetCompactExpansionDirection = WidgetCompactExpansionDirectionDown;
        settings.WidgetCapsuleArrangementMode = WidgetCapsuleArrangementFree;
        settings.WidgetCapsuleBarSpacing = DefaultWidgetCapsuleBarSpacing;
        settings.WidgetCapsuleBarPlacement = WidgetCapsuleBarPlacementFloating;
        settings.WidgetCapsuleBarDirection = WidgetCapsuleBarDirectionAuto;
        settings.WidgetCollapsedStyle = WidgetCollapsedStyleSmart;
        settings.WidgetCompactContentMode = WidgetCompactContentModeSmart;
        settings.WidgetCompactHideSensitiveContent = false;
        settings.WidgetCompactSettingsVersion = CurrentWidgetCompactSettingsVersion;
        settings.WidgetCompactAnimationEffect = WidgetCompactAnimationSlow;
        settings.WidgetCompactAnimationDurationMs = SlowWidgetCompactAnimationDurationMs;
        settings.WidgetCompactExpandDelayMs = SensitiveWidgetCompactExpandDelayMs;
        settings.WidgetCompactCollapseDelayMs = SensitiveWidgetCompactCollapseDelayMs;
        settings.WidgetCompactMediaCornerMode = WidgetCompactMediaCornerFollowWidget;
        settings.WidgetTitleIconMode = WidgetTitleIconModeColor;
        settings.WidgetShell.WidgetTitleAlignment = "Left";
        settings.WidgetShell.WidgetTitleFontSize = 0;
        settings.WidgetShell.WidgetTitleOpacity = 1;
        settings.WidgetShell.WidgetCompactHeight = 0;
        settings.WidgetShell.WidgetCompactHeightIsCustom = false;
        settings.WidgetShell.WidgetCompactCustomHeight = 0;
        settings.WidgetShell.FileGridSnapEnabled = false;
        settings.WidgetOpacity = DefaultWidgetOpacity;
        settings.IconSize = DefaultIconSize;
        settings.TextSize = DefaultTextSize;
        settings.LayoutDensityScale = DefaultLayoutDensityScale;
        settings.LayoutDensity = LayoutDensityStandard;
        settings.HorizontalSpacingScale = DefaultHorizontalSpacingScale;
        settings.VerticalSpacingScale = DefaultVerticalSpacingScale;
        settings.FileWidget.FileIconProfile = null;
        settings.FileNameWidthScale = DefaultFileNameWidthScale;
        settings.FileNameLineCount = DefaultFileNameLineCount;
        settings.ShowFileExtensions = false;
        settings.ShowImageFilesAsIcons = false;
        settings.FileStacksEnabled = true;
        settings.FileStackAutoStacking = false;
        settings.FileStackGroupBy = FileStackGroupByKind;
        settings.FileStackThreshold = DefaultFileStackThreshold;
        settings.FileStackOrderBy = FileStackOrderByWidget;
        settings.FileStackOpenMode = FileStackOpenModePopover;
        settings.FileStackPopoverLayout = FileStackPopoverLayoutGrid3;
        settings.FileStackPopoverStyle = FileStackPopoverStyleNeutral;
        settings.FileStackCustomRules = [];
        settings.FileStackUnmatchedBehavior = FileStackUnmatchedKeepLoose;
        settings.HideShortcutExtensionWhenShowingFileExtensions = true;
        settings.ShowHoverButtons = true;
        settings.WidgetHoverButtonActions = DefaultWidgetHoverButtonActions;
        settings.AutoCheckForUpdates = true;
        settings.SilentStartup = false;
        settings.QuickCaptureClipboardEnabled = false;
        settings.QuickCaptureImageClipboardEnabled = false;
        settings.QuickCaptureRecentLimit = QuickCaptureService.DefaultRecentLimit;
        settings.QuickCaptureShowCreatedTime = true;
        settings.QuickCaptureItemPreviewLineCount = DefaultQuickCaptureItemPreviewLineCount;
        settings.QuickCaptureListTextSize = 0;
        settings.QuickCaptureContentTextSize = 0;
        settings.QuickCaptureEditorEnterBehavior = EditorEnterBehaviorCtrlEnterSaves;
        settings.QuickCaptureDefaultFormat = QuickCaptureFormatMarkdown;
        settings.QuickCaptureWideLayout = QuickCaptureWideLayoutAuto;
        settings.QuickCaptureWideOpenMode = QuickCaptureWideOpenReading;
        settings.QuickCaptureAllowRemoteImages = false;
        settings.AttachmentStorageMode = AttachmentStorageModeLink;
        settings.QuickCaptureDefaultView = QuickCaptureDefaultViewRecords;
        settings.QuickCaptureTabStyle = WidgetTabStyleButton;
        settings.QuickCaptureShowTabBar = true;
        settings.QuickCaptureShowRecordsTab = true;
        settings.QuickCaptureShowPinnedTab = true;
        settings.QuickCaptureShowRecentTab = true;
        settings.TodoShowCompletedTasks = false;
        settings.TodoItemPreviewLineCount = DefaultTodoItemPreviewLineCount;
        settings.TodoListTextSize = 0;
        settings.TodoContentTextSize = 0;
        settings.TodoEditorEnterBehavior = EditorEnterBehaviorCtrlEnterSaves;
        settings.TodoShowFooterStats = false;
        settings.TodoShowClearCompletedButton = true;
        settings.TodoReminderEnabled = true;
        settings.TodoDefaultReminderOffsetMinutes = DefaultTodoReminderOffsetMinutes;
        settings.Todo.TodoAllDayReminderEnabled = true;
        settings.Todo.TodoAllDayReminderTimeMinutes = DefaultTodoAllDayReminderTimeMinutes;
        settings.Todo.TodoRecognizeTime = true;
        settings.Todo.TodoMorningMinutes = 540;
        settings.Todo.TodoNoonMinutes = 720;
        settings.Todo.TodoAfternoonMinutes = 900;
        settings.Todo.TodoEveningMinutes = 1200;
        settings.Todo.TodoBedtimeMinutes = 1320;
        settings.TodoUseWideDetailPane = true;
        settings.TodoLayoutMode = TodoLayoutModeAuto;
        settings.TodoAutoSelectFirstInWideLayout = true;
        settings.MusicUseArtworkBackdrop = true;
        settings.MusicEnableCoverHoverMotion = true;
        settings.MusicDisplayMode = MusicDisplayModeAuto;
        settings.MusicHideTimelineWhenUnavailable = true;
        settings.Music.MusicShowLyrics = true;
        settings.Music.MusicShowCapsuleLyrics = true;
        settings.Music.ResetPlaybackPreferences();
settings.Weather.WeatherPlaces = [];
settings.Weather.WeatherDefaultPlaceId = string.Empty;
settings.WeatherAutoLocation = true;
settings.WeatherCityName = string.Empty;
settings.WeatherLatitude = 0;
settings.WeatherLongitude = 0;
settings.WeatherTemperatureUnit = WeatherTemperatureUnitCelsius;
settings.WeatherWindSpeedUnit = WeatherWindSpeedUnitKmh;
settings.WeatherDefaultView = WeatherDefaultViewToday;
settings.WeatherSkin = WeatherSkinStandard;
settings.WeatherIconStyle = WeatherOptionKinds.DefaultIconStyle;
settings.WeatherDataSource = WeatherDataSourceMsn;
settings.WeatherShowForecast = true;
settings.WeatherShowSunrise = true;
settings.WeatherShowUvIndex = true;
settings.WeatherShowPrecipitation = true;
settings.WeatherShowHumidity = true;
settings.WeatherShowWind = true;
settings.WeatherShowPressure = false;
settings.WeatherRefreshIntervalMinutes = 60;
        settings.SearchHotkeyEnabled = true;
        settings.SearchHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
        settings.SearchHotkeyKey = 0x44;
        settings.Search.SearchHotkeyActivationKind = Models.HotkeyActivationKind.Chord;
        settings.SearchDisplayMode = "Spotlight";
        settings.SearchIncludeDeskBoxContent = true;
        settings.SearchEverythingEnabled = false;
        settings.Search.SearchFileIndexProvider = SearchSettingsSlice.DefaultFileIndexProvider;
        settings.SearchEverythingAdvancedSyntaxEnabled = false;
        settings.SearchShowRecommendations = true;
        settings.Search.SearchShowResumeBubble = true;
        settings.Search.SearchPopupAutoHide = true;
        settings.Search.SearchOpenOnSingleClick = false;
        settings.Search.SearchPopupFollowPointer = false;
        settings.Search.SearchResultDensity = "standard";
        settings.Search.SearchSolidFollowOpacity = false;
        settings.SearchMaxResults = DefaultSearchMaxResults;
        settings.SearchDefaultTab = "all";
        settings.SearchSaveHistory = true;
        settings.SearchAppIconAnimation = 0;
        settings.SearchPopupCustomX = null;
        settings.SearchPopupCustomY = null;
        settings.SearchPopupCustomWidth = null;
        settings.SearchPopupCustomHeight = null;
        settings.Search.SearchCategoryBarMode = "auto";
        settings.Search.SearchShowSortHeader = false;
        settings.Search.SearchDefaultSortColumn = "relevance";
        settings.Search.SearchIncludeClipboard = true;
        settings.Search.SearchIncludeCalculator = true;
        settings.Search.SearchShowDetailsPane = true;
        settings.Search.SearchIncludeWebFallback = true;
        settings.Search.SearchDefaultWebEngine = "bing";
        settings.Search.SearchCustomWebUrl = string.Empty;
        settings.Search.SearchQuickCreateTodoEnabled = true;
        settings.Search.SearchQuickCreateNoteEnabled = true;
        settings.Search.SearchQuickCreateDisplayMode = "always";
        settings.Search.SearchQuickCreateDefaultTarget = "todo";
        settings.Search.SearchQuickCreateShowHud = true;
        settings.Search.SearchCategoryLayout = SearchSettingsSlice.DefaultCategoryLayout;
        ApplyDefaultDesktopSearchPreferences(settings.Search);
        settings.TodoNewTaskPosition = TodoNewTaskPositionTop;
        settings.TodoDefaultFilter = TodoDefaultFilterAll;
        settings.TodoTabStyle = WidgetTabStyleButton;
        settings.TodoShowTabBar = true;
        settings.TodoShowAllTab = true;
        settings.TodoShowActiveTab = false;
        settings.TodoShowTodayTab = true;
        settings.Todo.TodoShowOverdueTab = true;
        settings.TodoShowThisWeekTab = false;
        settings.TodoShowThisMonthTab = false;
        settings.TodoShowImportantTab = true;
        settings.TodoShowCompletedTab = true;
        settings.ManagedDropAction = ManagedDropActionMove;
        settings.ManagedDragOutAction = ManagedDropActionMove;
        settings.DragOutModifierTipEnabled = true;
        settings.DragOutResultHintEnabled = true;
        settings.AutomaticBackupEnabled = DataBackupSettingsPolicy.DefaultEnabled;
        settings.AutomaticBackupIntervalMinutes = DataBackupSettingsPolicy.DefaultIntervalMinutes;
        settings.AutomaticBackupRetentionCount = DataBackupSettingsPolicy.DefaultRetentionCount;
        // Cloud cadence prefs reset like the local ones; the channel itself
        // (provider/url/path/user/toggles) stays preserved — see the policy.
        settings.CloudBackup.CloudBackupRetentionCount =
            CloudBackupSettingsPolicy.DefaultRetentionCount;
        settings.CloudBackup.CloudBackupIntervalMinutes =
            CloudBackupSettingsPolicy.DefaultIntervalMinutes;
        settings.GlobalHotkeyEnabled = DefaultGlobalHotkeyEnabled;
        settings.GlobalHotkeyActivationKind = DefaultGlobalHotkeyActivationKind;
        settings.GlobalHotkeyModifiers = DefaultGlobalHotkeyModifiers;
        settings.GlobalHotkeyKey = DefaultGlobalHotkeyKey;
        settings.DesktopDoubleClickEnabled = false;
        settings.Core.EnableShellContextMenu = !AppDistributionService.Current.IsMicrosoftStore;
        settings.DoubleClickToOpen = true;
        settings.FileWidgetFolderOpenBehavior = FileWidgetFolderOpenBehaviorNames.Explorer;
        settings.FileItemSystemContextMenuEnabled = false;
        settings.FileWidget.FileMenuToolbarLayout = FileMenuPreferences.Labels;
        settings.FileWidget.FileMenuEntries = [];
        settings.FileWidget.FileMenuArchiveTool = ArchiveToolIds.Auto;
        settings.HideShortcutArrowOverlay = true;
        settings.ResizeSnapEnabled = true;
        settings.WidgetSnapSpacing = DefaultWidgetSnapSpacing;
settings.ShowListItemDetails = false;
settings.ShowFileItemPathTooltips = true;
settings.FileWidget.ShowFileWidgetScrollBar = true;
settings.CustomAccentColor = "#0078D4";
settings.FocusClickedWidgetOnRaise = false;
        ApplyDefaultClipboardPreferences(settings.Clipboard, preserveExcludedApps: true);
        // An enabled Clipboard widget keeps recording across a restore; see
        // ClipboardRecordingPolicy.
        ClipboardRecordingPolicy.ApplyClipboardWidgetEnabledState(
            settings.Clipboard,
            FeatureWidgetSettings.IsEnabled(settings, WidgetKind.Clipboard));
    }

    public SettingsService(ISettingsPersistenceSink? persistenceSink = null)
    {
        _settingsPath = InitializeSettingsPath(DeskBoxDataPathService.Current.DataDirectory);
        OrganizationHistory = new DesktopOrganizationHistoryStore(
            Path.Combine(Path.GetDirectoryName(_settingsPath)!, "desktop-organization-history.json"));
        Layout = new WidgetLayoutStore(
            Path.Combine(Path.GetDirectoryName(_settingsPath)!, "widget-layout.json"));
        _persistenceSink = persistenceSink ?? new LocalPersistenceSink();
        CustomWidgetLocalFileEngine.ConfiguredExportRootProvider = () => CommittedExportRoot;
    }

    internal SettingsService(string dataDir, ISettingsPersistenceSink? persistenceSink = null)
    {
        _settingsPath = InitializeSettingsPath(dataDir);
        OrganizationHistory = new DesktopOrganizationHistoryStore(
            Path.Combine(dataDir, "desktop-organization-history.json"));
        Layout = new WidgetLayoutStore(
            Path.Combine(dataDir, "widget-layout.json"));
        _persistenceSink = persistenceSink ?? new LocalPersistenceSink();
    }

    private readonly ISettingsPersistenceSink _persistenceSink;

    // Process-local commit sequence handed to the persistence sink; the
    // latest outbound id doubles as the echo-suppression token for reload
    // pushes coming back from the process that applied our snapshot.
    private long _commitSequence;
    private long _lastOutboundCommitId;
    private bool _lastCommitIncludedLayout;
    private bool _lastCommitWroteSettingsFile;
    private byte[]? _lastPersistedSettingsSha256;
    private long _settingsFileWriteCount;
    private long _layoutFileWriteCount;

    internal long SettingsFileWriteCountForTesting => Volatile.Read(ref _settingsFileWriteCount);

    internal long LayoutFileWriteCountForTesting => Volatile.Read(ref _layoutFileWriteCount);

    /// <summary>
    /// FileSafety-domain store owning the desktop-organization undo receipts.
    /// Local-layer data (machine-local transaction state) — deliberately not
    /// part of settings.json so it can never join the sync layer. Loaded and
    /// migrated inside <see cref="LoadAsync"/>.
    /// </summary>
    public DesktopOrganizationHistoryStore OrganizationHistory { get; }

    /// <summary>
    /// Device-domain store owning widget-layout.json — widget configs, groups,
    /// per-topology layouts, deletion tombstones and group-navigation defaults.
    /// Loaded and adopted inside <see cref="LoadAsync"/>. While it reports
    /// non-authoritative the settings writer keeps emitting the layout keys
    /// so an interrupted migration loses nothing; once authoritative the
    /// writer strips them (single owner, no dual-write).
    /// </summary>
    public WidgetLayoutStore Layout { get; }

    internal string ManagedStorageMigrationDirectory =>
        Path.Combine(Path.GetDirectoryName(_settingsPath)!, "managed-storage-migrations");

    private static string InitializeSettingsPath(string dataDir)
    {
        Directory.CreateDirectory(dataDir);
        return Path.Combine(dataDir, "settings.json");
    }

    /// <summary>
    /// Load settings from disk. Creates default settings if file doesn't exist.
    /// </summary>
    public async Task LoadAsync()
    {
        LoadCommitFailed = false;
        _lastPersistedSettingsSha256 = null;
        try
        {
            await MigrateLegacySettingsIfNeededAsync();

            bool loadedJsonHadAutoStartDefaultApplied = false;
            var diskFormat = default(SettingsFileCompatibility.Document);
            ResilientJsonLoadResult<AppSettings> loadResult =
                await ResilientJsonStore.LoadWithResultAsync(
                    _settingsPath,
                    json =>
                    {
                        try
                        {
                            AppSettings parsed = JsonSerializer.Deserialize(json, SettingsJsonContext.Default.AppSettings)
                                ?? throw new InvalidDataException("DeskBox settings JSON is empty.");
                            diskFormat = SettingsFileCompatibility.Inspect(json, parsed);
                            loadedJsonHadAutoStartDefaultApplied = parsed.Core.AutoStart || parsed.Core.AutoStartDefaultApplied || AutoStartDefaultPolicy.HasAutoStartDefaultAppliedProperty(json);
                            return parsed;
                        }
                        catch (JsonException) when (SettingsFileCompatibility.IsFutureDocument(json, out int rawVer))
                        {
                            ResilientJsonStore.PreserveFutureSchemaCopyIfMissing(_settingsPath, json, rawVer);
                            var fallback = new AppSettings { DefaultManagedStorageRootPath = ManagedStoragePathService.GetRecommendedPath() };
                            ApplyDefaultPreferences(fallback);
                            fallback.SchemaVersion = rawVer;
                            return fallback;
                        }
                    },
                    () => new AppSettings(),
                    "SettingsService");
            bool loadedFromDisk = loadResult.Source is
                ResilientJsonLoadSource.Primary or
                ResilientJsonLoadSource.Backup;
            _settingsReadIncomplete = loadResult.ReadIncomplete ||
                (loadResult.Source == ResilientJsonLoadSource.Primary && diskFormat.NeedsRecovery &&
                 !await SettingsFileCompatibility.TryRecoverAsync(_settingsPath, loadResult.Value, diskFormat.EarlierPresentation));
            LastLoadRecoveryState = loadResult.Source switch
            {
                ResilientJsonLoadSource.Primary => SettingsLoadRecoveryState.Primary,
                ResilientJsonLoadSource.Backup => SettingsLoadRecoveryState.RecoveredFromBackup,
                ResilientJsonLoadSource.DefaultAfterFailure => SettingsLoadRecoveryState.DefaultsAfterFailure,
                _ => SettingsLoadRecoveryState.DefaultsForMissingFile
            };
            if (_settingsReadIncomplete)
            {
                LoadCommitFailed = true;
                App.Log("[SettingsService] Deferred load: profile is still in use.");
                return;
            }
            lock (_lock)
            {
                _settings = loadResult.Value;
                _prePreviewSettings = null;
                // A settings.json stamped by a NEWER build must never be
                // overwritten by this one: the typed model silently drops its
                // unknown fields, so a save would strip them irreversibly
                // (and the stripped file would never re-migrate). Same stance
                // the widget-layout store takes via Layout.CanWrite.
                _settingsSchemaNewerThanBuild = loadedFromDisk &&
                    _settings.SchemaVersion > SettingsMigrationPipeline.CurrentSchemaVersion;
                if (_settingsSchemaNewerThanBuild)
                {
                    App.Log(
                        $"[SettingsService] settings.json schema {_settings.SchemaVersion} is newer " +
                        $"than this build ({SettingsMigrationPipeline.CurrentSchemaVersion}); " +
                        "this session's changes cannot persist");
                }
            }

            bool changed;
            int loadedSettingsSchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion;
            lock (_lock)
            {
                changed = loadedFromDisk && diskFormat.NeedsProjection;
                if (!loadedFromDisk)
                {
                    ApplyDefaultPreferences(_settings);
                    if (_settings.SchemaVersion != SettingsMigrationPipeline.CurrentSchemaVersion)
                    {
                        // A newly created or recovery-default profile already
                        // contains current defaults. Historical migrations are
                        // only for settings that were actually loaded from disk.
                        _settings.SchemaVersion = SettingsMigrationPipeline.CurrentSchemaVersion;
                        changed = true;
                    }
                    if (string.IsNullOrWhiteSpace(_settings.DefaultManagedStorageRootPath))
                    {
                        _settings.DefaultManagedStorageRootPath =
                            ManagedStoragePathService.GetRecommendedPath();
                        changed = true;
                    }
                }

                // Run schema migrations if the loaded version is older than current.
                // Copy-on-write: the pipeline returns the migrated graph (or the
                // input untouched on failure) and this service swaps the reference.
                loadedSettingsSchemaVersion = _settings.SchemaVersion;
                var migrationPipeline = new SettingsMigrationPipeline();
                (_settings, bool migrationsApplied) = migrationPipeline.RunMigrationsOnCopy(_settings);
                changed |= migrationsApplied;
                if (loadedFromDisk && loadedSettingsSchemaVersion < 16)
                {
                    changed |= Migration_10_To_11.MigrateLegacyPre160SearchState(_settings);
                }
                changed |= AutoStartDefaultPolicy.TryPreserveLegacyOptOut(
                    _settings,
                    loadedFromDisk,
                    loadedJsonHadAutoStartDefaultApplied);

                // Schema migration treats every existing profile as having resolved
                // the legacy default file-widget setup. Only a genuinely missing
                // settings file represents a new profile that may still be offered
                // the default widget on its first interactive launch. Recovery after
                // a load failure must not manufacture new widgets.
                bool shouldResolveInitialFileWidgetSetup =
                    LastLoadRecoveryState == SettingsLoadRecoveryState.DefaultsAfterFailure;
                if (LastLoadRecoveryState == SettingsLoadRecoveryState.DefaultsForMissingFile)
                {
                    _settings.WidgetLayout.AdaptiveDisplayLayout = true;
                    _settings.HasResolvedInitialFileWidgetSetup = false;
                    changed = true;
                }
                else if (shouldResolveInitialFileWidgetSetup &&
                         !_settings.HasResolvedInitialFileWidgetSetup)
                {
                    _settings.HasResolvedInitialFileWidgetSetup = true;
                    changed = true;
                }

                changed |= PerformanceSettingsPolicy.Normalize(_settings);
                changed |= NormalizePresentationSettings(_settings);
                changed |= NormalizeAppearanceSettings(_settings);
                changed |= NormalizeFeatureWidgetSettings(_settings);
                changed |= NormalizeWidgetContentSettings(_settings);
                changed |= NormalizeWidgetTopologyLayouts(_settings);
                // NormalizeOrganizerSettings deliberately does not run here:
                // rule validity is judged against the widget list, which the
                // device-layer split moved into widget-layout.json — merged
                // only later in this load. It once ran here and treated every
                // enabled rule's target as deleted, disabling the rule and
                // the master switch on every boot (feedback #553 family).
                changed |= NormalizeHotkeySettings(_settings);
                changed |= NormalizeSearchSettings(_settings);
                changed |= NormalizeClipboardSettings(_settings, reconcileRecording: false);
                changed |= NormalizeQuickCaptureSettings(_settings);
                changed |= NormalizeTodoSettings(_settings);
                changed |= NormalizeWeatherSettings(_settings);
                changed |= NormalizeDeletionSettings(_settings);
                changed |= DataBackupSettingsPolicy.Normalize(_settings);

                // Suspend organizer normalization for the rest of the load:
                // until the layout merge lands, the widget list is empty or
                // legacy, and rule-deletion decisions made against it are
                // wrong. This also covers a save racing the unlocked layout
                // await — the write path skips the organizer normalize while
                // this is false.
                _widgetLayoutMerged = false;
            }

            // Device-layer migration: widget-layout.json either loads its own
            // data (which then wins over any legacy keys still inside
            // settings.json) or adopts the migrated, normalized legacy slice.
            // While adoption is pending the settings writer keeps the layout
            // keys so nothing is lost; once authoritative the writer strips
            // them and the layout file is the single owner.
            WidgetLayoutLoadResult layoutResult =
                await Layout.LoadAsync(
                    _settings.WidgetLayout,
                    allowRollbackQuarantineRecovery: loadedFromDisk && loadedSettingsSchemaVersion >= 16);
            if (layoutResult.ReadIncomplete)
            {
                // A previous layout can be missing active rule targets. Do not
                // prune them or publish a new settings/layout pair from it.
                _settingsReadIncomplete = true;
                LoadCommitFailed = true;
                return;
            }
            lock (_lock)
            {
                _settings.WidgetLayout.CopyFrom(layoutResult.Data);
                _widgetLayoutMerged = layoutResult.Authoritative;
                if (layoutResult.Authoritative)
                {
                    if (Layout.LoadedSchemaVersion > 0 && Layout.LoadedSchemaVersion < 2)
                    {
                        changed |= Migration_10_To_11.MigrateLegacyPre160SearchState(_settings);
                    }

                    // File-won data has not seen this session's normalize
                    // passes — re-run the ones that own layout members
                    // (idempotent on an adopted seed, safe unconditionally).
                    changed |= NormalizeWidgetContentSettings(_settings);
                    changed |= NormalizeFeatureWidgetSettings(_settings);
                    if (loadedFromDisk && loadedSettingsSchemaVersion < 22 && _settings.SchemaVersion >= 22)
                        Migration_21_To_22.ApplyRecordingPreferences(_settings);
                    changed |= NormalizeWidgetTopologyLayouts(_settings);
                    // The organizer normalize READS layout members: rule
                    // validity is judged against this merged list, and its
                    // ManagedFolderName backfill must precede the deletion
                    // normalize's stale-widget pruning (an unfilled path is
                    // a pruning condition). Skipped on the non-authoritative
                    // failure branch on purpose: an untrusted widget list
                    // must not make rule-deletion decisions.
                    changed |= NormalizeOrganizerSettings(_settings);
                    if (!loadedFromDisk &&
                        ManagedStoragePathService.TryInferUnanimousManagedStorageRoot(
                            _settings.Widgets, _settings.DeletedWidgetIds, _settings.DefaultManagedStorageRootPath,
                            AppDistributionService.Current.IsMicrosoftStore, requireExistingDirectory: false, out string recoveredRoot))
                    {
                        App.Log($"[SettingsService] Reconciled default managed storage root from surviving widget layout: '{_settings.DefaultManagedStorageRootPath}' -> '{recoveredRoot}'.");
                        _settings.DefaultManagedStorageRootPath = recoveredRoot;
                        changed = true;
                    }
                    changed |= NormalizeDeletionSettings(_settings);
                    changed |= ClearRetiredQuickCaptureClipboardFlags(_settings);
                }

                // Only the merged device layout knows whether the clipboard
                // widget is running. Never migrate consent against an empty seed.
                changed |= ClipboardRecordingPolicy.RepairClipboardWidgetRequiresRecording(_settings);
                changed |= layoutResult.NeedsPersist;
                if (loadedFromDisk && !_settingsSchemaNewerThanBuild)
                    RememberCommittedChoices(SettingsHostPreferences.Read(_settings));
            }

            // Local-layer migration: the FileSafety-domain history store
            // adopts the legacy settings list only once its own file is
            // durable. If the migration write failed, the legacy list stays
            // so the next launch retries instead of losing receipts.
            bool historyStoreReady = await OrganizationHistory.LoadAsync(
                _settings.RecentOrganizationHistory);
            if (historyStoreReady && _settings.RecentOrganizationHistory.Count > 0)
            {
                _settings.RecentOrganizationHistory = [];
                changed = true;
            }

            // Normalizing the independent layout can request a commit even
            // when the settings projection is already byte-for-byte current.
            bool projectedPrimary = loadResult.Source == ResilientJsonLoadSource.Primary && diskFormat.Projected;
            if (projectedPrimary || (!changed && loadedFromDisk))
                _lastPersistedSettingsSha256 = TryComputeFileSha256(_settingsPath);
            if (changed)
            {
                LoadCommitFailed = !await SaveToFileOnlyAsync(allowUnchangedSettingsSkip: projectedPrimary);
            }
            if (projectedPrimary && !LoadCommitFailed && (!changed || !_lastCommitWroteSettingsFile) &&
                _persistenceSink is LocalPersistenceSink)
            {
                await SettingsFileCompatibility.MirrorAsync(_settingsPath, SettingsCompatibilityFields.Capture(_settings));
            }
        }
        catch (Exception ex)
        {
            _lastPersistedSettingsSha256 = null;
            App.Log($"[SettingsService] Failed to load settings: {ex}");
            LastLoadRecoveryState = SettingsLoadRecoveryState.DefaultsAfterFailure;
            lock (_lock)
            {
                _settings = new AppSettings();
                _prePreviewSettings = null;
            }
            ApplyDefaultPreferences(_settings);
            _settings.HasResolvedInitialFileWidgetSetup = true;
            try
            {
                // The layout file survives a settings.json failure
                // independently — re-adopt it so one corrupt file does not
                // take the whole desktop down with it.
                WidgetLayoutLoadResult layoutResult =
                    await Layout.LoadAsync(_settings.WidgetLayout);
                lock (_lock)
                {
                    _settings.WidgetLayout.CopyFrom(layoutResult.Data);
                    // Own the merged-flag state explicitly: a successful
                    // recovery re-adoption trusts the file data (rules are
                    // empty in a defaults session either way), a failed one
                    // keeps organizer normalization suspended for the
                    // session — an untrusted list must not make
                    // rule-deletion decisions.
                    _widgetLayoutMerged = layoutResult.Authoritative;
                }
            }
            catch (Exception layoutEx) when (layoutEx is not OperationCanceledException)
            {
                App.Log(
                    $"[SettingsService] Layout recovery after settings failure failed: " +
                    layoutEx.Message);
            }
        }
    }

    private async Task MigrateLegacySettingsIfNeededAsync()
    {
        if (File.Exists(_settingsPath))
        {
            return;
        }

        var legacyPath = Path.Combine(AppContext.BaseDirectory, "data", "settings.json");
        if (!File.Exists(legacyPath))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(legacyPath);
            // Same commit protocol as every later save (unique temp file,
            // then move into place): a write interrupted here must leave no
            // primary file at all, so the next launch retries the migration
            // instead of loading - and then quarantining - a torn copy.
            await ResilientJsonStore.SaveAsync(_settingsPath, json);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SettingsService] Failed to migrate legacy settings: {ex.Message}");
        }
    }

    /// <summary>
    /// Save settings to disk immediately.
    /// </summary>
    public async Task SaveAsync(bool notifySubscribers = true)
    {
        await CommitImmediatelyAsync(allowUnchangedSettingsSkip: true);
        if (notifySubscribers)
        {
            NotifySettingsChangedSafely();
        }
    }

    /// <summary>
    /// Persists settings and reports whether the atomic file replacement
    /// succeeded. Transactional callers use this before retiring a live
    /// surface so a disk failure can still roll back safely.
    /// </summary>
    public async Task<bool> SaveCheckedAsync(bool notifySubscribers = true)
    {
        bool saved = await CommitImmediatelyAsync(allowUnchangedSettingsSkip: false);
        if (saved && notifySubscribers)
        {
            NotifySettingsChangedSafely();
        }

        return saved;
    }

    /// <summary>
    /// Cancels the debounce delay and persists the latest in-memory settings.
    /// Used by shutdown and Windows end-session handling.
    /// </summary>
    public Task<bool> FlushPendingSaveAsync(bool notifySubscribers = false)
    {
        return SaveCheckedAsync(notifySubscribers);
    }

    private async Task<bool> SaveToFileOnlyAsync(bool allowUnchangedSettingsSkip = false, HostCommit? external = null)
    {
        if (_settingsReadIncomplete)
        {
            ReportPersistenceFailure(new SettingsPersistenceFailure(
                "save", "Reload the complete profile before saving changes.", DateTimeOffset.UtcNow));
            return false;
        }
        if (_settingsSchemaNewerThanBuild)
        {
            string schemaNewerReason =
                "settings.json schema " + _settings.SchemaVersion +
                " is newer than this build understands; settings changes cannot persist";
            App.Log($"[SettingsService] Save refused: {schemaNewerReason}");
            // Report the refusal through the same failure channel the
            // layout store uses: a downgrade session silently dropping
            // every settings change (while widget-layout refusals DO warn)
            // is the inconsistent half the user cannot diagnose.
            var schemaNewerFailure = new SettingsPersistenceFailure(
                "save",
                schemaNewerReason,
                DateTimeOffset.UtcNow);
            LastPersistenceFailure = schemaNewerFailure;
            try
            {
                PersistenceFailed?.Invoke(schemaNewerFailure);
            }
            catch (Exception notificationException)
            {
                App.Log(
                    $"[SettingsService] Persistence failure observer threw: " +
                    notificationException);
            }

            return false;
        }

        // The settings window waits for a final worker flush while closing.
        // A preceding IPC write must release the gate without the window's
        // dispatcher. Host persistence observers enqueue their own UI work.
        // SaveAsync / SaveCheckedAsync still notify SettingsChanged on the
        // caller's context after this method releases the gate.
        bool resumeOnCaller = _persistenceSink is not RemoteSettingsPersistenceSink;
        await FileWriteLock.WaitAsync().ConfigureAwait(resumeOnCaller);
        try
        {
            if (external is not null && !await external.PrepareAsync(this))
            {
                ReportPersistenceFailure(new SettingsPersistenceFailure("settings.commit",
                    "The profile or protected preferences changed. Reopen Settings and retry.", DateTimeOffset.UtcNow));
                return false;
            }
            long commitId = Interlocked.Increment(ref _commitSequence);
            Volatile.Write(ref _lastOutboundCommitId, commitId);
            SettingsPersistenceCommit commit;
            lock (_lock)
            {
                commit = new SettingsPersistenceCommit(
                    commitId,
                    external?.Proposal ?? _settings,
                    _widgetLayoutMerged,
                    allowUnchangedSettingsSkip) { IsExternal = external is not null };
            }

            bool saved = await _persistenceSink.SaveAsync(this, commit).ConfigureAwait(resumeOnCaller);
            if (!saved)
            {
                // Deep review R13 (R12 debt ①): the refusal path (sink
                // returns false without throwing) reports through the same
                // channel as exceptions — the settings host's save-failed
                // banner rides this event, and a silent false used to leave
                // the user editing a surface that would not persist. Sinks
                // log their detailed reasons; this raise is the single
                // owner of the notification.
                ReportPersistenceFailure(new SettingsPersistenceFailure(
                    "save",
                    "persistence sink refused the commit",
                    DateTimeOffset.UtcNow));
                return false;
            }

            bool refreshHost = external?.Publish(this) == true;
            lock (_lock) refreshHost |= _preferences.TakeSearchReload();
            if (refreshHost) SettingsIpcMethodRouter.MarkResidentMerge();
            LastPersistenceFailure = null;
            try
            {
                PersistenceSucceeded?.Invoke();
                if (_lastCommitWroteSettingsFile || external is not null || refreshHost)
                {
                    LocalPersistCompleted?.Invoke(commitId);
                }
                if (_lastCommitIncludedLayout)
                {
                    LayoutPersistCompleted?.Invoke();
                }
            }
            catch (Exception observerException)
            {
                App.Log(
                    $"[SettingsService] Local persist observer threw: " +
                    observerException);
            }

            return true;
        }
        catch (Exception ex)
        {
            var failure = new SettingsPersistenceFailure(
                "save",
                ex.Message,
                DateTimeOffset.UtcNow);
            LastPersistenceFailure = failure;
            App.Log($"[SettingsService] Failed to save settings: {ex}");
            try
            {
                PersistenceFailed?.Invoke(failure);
            }
            catch (Exception notificationException)
            {
                App.Log(
                    $"[SettingsService] Persistence failure observer threw: " +
                    notificationException);
            }
            return false;
        }
        finally
        {
            FileWriteLock.Release();
        }
    }

    /// <summary>
    /// Merges an authoritative widget-layout slice pushed by the main
    /// process (batch R2) into this process's mirror and broadcasts
    /// SettingsChanged, so every layout-reading surface (group list,
    /// displays, capsule counts) re-projects live state. Pure memory merge —
    /// no file IO, no persistence.
    /// </summary>
    public bool ApplyExternalLayout(string layoutJson)
    {
        if (string.IsNullOrWhiteSpace(layoutJson))
        {
            return false;
        }

        WidgetLayoutSettingsSlice? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<WidgetLayoutSettingsSlice>(
                layoutJson,
                SettingsJsonContext.Default.WidgetLayoutSettingsSlice);
        }
        catch (System.Text.Json.JsonException ex)
        {
            App.Log($"[SettingsService] External layout parse failed: {ex}");
            return false;
        }

        if (parsed is null)
        {
            return false;
        }

        lock (_lock)
        {
            _settings.WidgetLayout.CopyFrom(parsed);
        }

        NotifySettingsChangedSafely(SettingsChangeKind.General);
        return true;
    }

    /// <summary>
    /// Serializes this process's current widget-layout slice (the settings
    /// host sends this back in write commands and preview payloads).
    /// </summary>
    public string SerializeCurrentLayout()
    {
        lock (_lock)
        {
            return System.Text.Json.JsonSerializer.Serialize(
                _settings.WidgetLayout,
                SettingsJsonContext.Default.WidgetLayoutSettingsSlice);
        }
    }

    /// <summary>
    /// Serializes this process's current AppSettings graph — the settings
    /// host's boot-adoption source (<c>settings.snapshot</c>, batch R8).
    /// Unlike the disk writer this never strips the layout keys: the live
    /// widget-layout slice travels inside the graph so a fresh host mirror
    /// starts complete.
    /// </summary>
    public string SerializeCurrentSettings()
    {
        lock (_lock) return _preferences.Snapshot(SerializeSettingsSnapshot(_settings), SettingsHostPreferences.Read(_settings));
    }

    private static string SerializeSettingsSnapshot(AppSettings settings) =>
        System.Text.Json.JsonSerializer.Serialize(
            settings,
            SettingsJsonContext.Default.AppSettings);

    /// <summary>
    /// Settings-host boot adoption (batch R8): replaces the host's former
    /// disk <see cref="LoadAsync"/>. The MAIN process's in-memory graph is
    /// authoritative and always at least as fresh as disk (debounced saves
    /// lag memory), so the host adopts its serialized snapshot verbatim:
    /// no disk reads (a corrupt settings.json + .bak pair must not seed a
    /// defaults graph that a later host commit would push back over the
    /// main process), no load-time store writes (seed adoption, .bak
    /// promotion, legacy migration all belong to the single writer), no
    /// migration pass (the main process ran it before its pipe server
    /// started). Throws on parse failure so the host boot fails loudly
    /// instead of running on a fabricated graph.
    /// </summary>
    public void AdoptExternalSnapshot(string settingsJson)
    {
        AppSettings? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                settingsJson,
                SettingsJsonContext.Default.AppSettings);
        }
        catch (System.Text.Json.JsonException ex)
        {
            throw new InvalidOperationException(
                "Main-process settings snapshot parse failed", ex);
        }

        if (parsed is null)
        {
            throw new InvalidOperationException(
                "Main-process settings snapshot was empty");
        }
        SettingsFileCompatibility.Inspect(settingsJson, parsed);
        var (revision, versions) = HostPreferenceCommit.ReadRevision(settingsJson);

        lock (_lock)
        {
            Interlocked.Increment(ref _reloadGeneration);
            _settings = parsed;
            _preferences.Adopt(SettingsHostPreferences.Read(parsed), revision, versions);
            _committedStorage = CommittedStorage.Read(parsed);
            _prePreviewSettings = null;
            _settingsSchemaNewerThanBuild = parsed.SchemaVersion > SettingsMigrationPipeline.CurrentSchemaVersion;
            _lastPersistedSettingsSha256 = null;
            // The layout domain arrived inside the graph; keep the merged
            // flag consistent with a completed disk load (its consumers —
            // the local sink's layout commit/stripping and the organizer
            // normalize gate — only run under the main process's local
            // sink, but consistent state costs nothing).
            _widgetLayoutMerged = true;
            LastLoadRecoveryState = SettingsLoadRecoveryState.Primary;
        }
    }

    /// <summary>
    /// Echo-suppression token (batch 3a): a reload push carrying this commit
    /// id is the round-trip of the latest write this process initiated and
    /// must not be reloaded.
    /// </summary>
    internal bool IsLatestOutboundCommit(long commitId) =>
        commitId != 0 && Volatile.Read(ref _lastOutboundCommitId) == commitId;

    internal long LatestOutboundCommitId => Volatile.Read(ref _lastOutboundCommitId);

    /// <summary>
    /// Runs a field-level graph mutation under the same lock the external
    /// snapshot/preview apply holds (R12 debt ② "病 A", implemented in deep
    /// review R13). Those applies SWAP the whole <c>_settings</c> reference
    /// on a router pool thread, so an unsynchronized read-modify-write on
    /// the UI thread (find the group, then assign) could straddle the swap
    /// and write into the orphaned outgoing graph — a silently lost edit.
    /// Every writer that reaches into the layout graph field-by-field must
    /// go through this gate. Do nothing slow inside: the pool-thread apply
    /// serializes the whole graph under the same lock.
    /// </summary>
    internal void MutateGraphUnderLock(Action mutation)
    {
        lock (_lock)
        {
            mutation();
            _preferences.ObserveLocal(_settings);
        }
    }

    /// <summary>
    /// Sinks report their own failures through this channel so a refusal
    /// (sink returns false without throwing) reaches the same
    /// <see cref="PersistenceFailed"/> observers as exceptions do (R12
    /// debt ①, implemented in deep review R13): a refused remote commit
    /// previously vanished into the log while the user kept editing a
    /// settings surface that would not persist.
    /// </summary>
    internal void ReportPersistenceFailure(SettingsPersistenceFailure failure)
    {
        LastPersistenceFailure = failure;
        try
        {
            PersistenceFailed?.Invoke(failure);
        }
        catch (Exception notificationException)
        {
            App.Log(
                $"[SettingsService] Persistence failure observer threw: " +
                notificationException);
        }
    }

    /// <summary>
    /// Applies a settings snapshot serialized by another process (the
    /// settings host's commit, batch 3a): parse, schema gate, preserve the
    /// main-owned runtime markers, swap the in-memory state, persist through
    /// the normal path, then broadcast SettingsChanged and raise
    /// <see cref="ExternalSnapshotApplied"/> for diff-driven appliers.
    /// </summary>
    /// <summary>
    /// Batch R12 security audit: JSON allows an explicit null to overwrite
    /// a settable collection's non-null default, and every consumer reads
    /// these as never-null — a crafted snapshot (or a buggy peer) would
    /// plant nulls that surface as NREs much later. Reject at the gate.
    /// The slice objects themselves are get-only and cannot be nulled.
    /// </summary>
    private static bool SnapshotCarriesNullCollections(AppSettings parsed) =>
        parsed.WidgetLayout.Widgets is null ||
        parsed.WidgetLayout.WidgetGroups is null ||
        parsed.WidgetLayout.FeatureWidgetEnabledStates is null ||
        parsed.WidgetLayout.WidgetTopologyLayouts is null ||
        parsed.WidgetLayout.DeletedWidgetIds is null ||
        parsed.FileWidget.FileStackCustomRules is null ||
        parsed.DesktopOrganization.RecentOrganizationHistory is null ||
        parsed.DesktopOrganization.DesktopOrganizationRules is null ||
        parsed.WidgetShell.WidgetCapsuleBarOrder is null ||
        parsed.WidgetShell.WidgetCapsuleFreePlacements is null ||
        parsed.Weather.WeatherPlaces is null ||
        parsed.Weather.WeatherPlaces.Any(place => place is null) ||
        parsed.Clipboard.ClipboardExcludedApps is null;

    public static void ApplyDefaultClipboardPreferences(
        ClipboardSettingsSlice clipboard,
        bool preserveExcludedApps = false)
    {
        clipboard.ClipboardCaptureText = true;
        clipboard.ClipboardCaptureImages = true;
        clipboard.ClipboardCaptureFiles = true;
        clipboard.ClipboardMaxImageSizeMb = 32;
        clipboard.ClipboardMaxTextSizeMb = 4;
        clipboard.ClipboardClickBehavior = ClipboardSettingsSlice.ClickCopyOnSinglePasteOnDouble;
        clipboard.ClipboardDefaultPastePlainText = false;
        clipboard.ClipboardMoveToTopOnReuse = false;
        clipboard.ClipboardViewMode = ClipboardSettingsSlice.ViewModeStandard;
        clipboard.ClipboardTabDisplayMode = ClipboardSettingsSlice.TabDisplayIconAndText;
        clipboard.ClipboardTabLayout = ClipboardSettingsSlice.DefaultTabLayout;
        clipboard.ClipboardCardDensity = ClipboardSettingsSlice.DensityStandard;
        clipboard.ClipboardShowSourceApp = true;
        clipboard.ClipboardIgnoreSystemPrivacyFormats = true;
        clipboard.ClipboardSensitiveProtectionMode = ClipboardSettingsSlice.SecretProtectionMask;
        if (!preserveExcludedApps)
        {
            clipboard.ClipboardExcludedApps = [];
        }
        clipboard.ClipboardMaxItems = 500;
        clipboard.ClipboardRetentionDays = 30;
        // New profiles do not record until the Clipboard widget (or its
        // onboarding card) or the recording switch is turned on.
        clipboard.ClipboardRecordingEnabled = false;
        clipboard.ClipboardRecordingPinnedByUser = false;
        clipboard.ClipboardStandaloneRecordingAllowed = false;
        clipboard.ClipboardIncludeInAutomaticBackup = false;
        clipboard.ClipboardHotkeyEnabled = true;
        clipboard.ClipboardHotkeyActivationKind = HotkeyActivationKind.Chord;
        clipboard.ClipboardHotkeyModifiers = (int)HotkeyModifierKeys.Alt;
        clipboard.ClipboardHotkeyKey = ClipboardSettingsSlice.DefaultHotkeyKey;
        clipboard.ClipboardPopupPlacementMode = ClipboardSettingsSlice.PopupFollowCaret;
        clipboard.ClipboardDoubleCopyAction = ClipboardSettingsSlice.DoubleCopyNone;
        clipboard.ClipboardFetchUrlTitles = false;
    }

    public static void ApplyDefaultDesktopSearchPreferences(SearchSettingsSlice search)
    {
        search.SearchDesktopHandoffMode = SearchSettingsSlice.DefaultDesktopHandoffMode;
        search.SearchDesktopShowHistory = true;
        search.SearchDesktopShowRecentOpened = true;
        search.SearchDesktopPrivacyMask = false;
    }

    public Task<bool> ApplyExternalSnapshotAsync(string settingsJson) => ApplyHostSnapshotAsync(settingsJson);

    internal async Task<bool> ApplyHostSnapshotAsync(string settingsJson,
        HostPreferenceCommit? transaction = null, bool fromPipe = false)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return default;
        }

        AppSettings? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                settingsJson,
                SettingsJsonContext.Default.AppSettings);
        }
        catch (System.Text.Json.JsonException ex)
        {
            App.Log($"[SettingsService] External snapshot parse failed: {ex}");
            return default;
        }

        if (parsed is null)
        {
            return default;
        }

        if (SnapshotCarriesNullCollections(parsed))
        {
            App.Log("[SettingsService] External snapshot carried explicit nulls into non-nullable collections; refused");
            return default;
        }

        var format = SettingsFileCompatibility.Inspect(settingsJson, parsed);
        if (_settingsSchemaNewerThanBuild || _settingsReadIncomplete || format.LegacyRewrite ||
            parsed.SchemaVersion > SettingsMigrationPipeline.CurrentSchemaVersion ||
            !SettingsHostEdits.TryRead(settingsJson, parsed, out var edits) ||
            fromPipe && transaction.HasValue != (edits is not null))
        {
            App.Log($"[SettingsService] Incompatible external settings snapshot ({parsed.SchemaVersion}); refused");
            return default;
        }

        WeatherPlaceBook.Normalize(parsed.Weather);
        var external = new HostCommit(parsed, edits, transaction, format.EarlierPresentation);
        if (!await SaveToFileOnlyAsync(external: external)) return default;

        NotifySettingsChangedSafely(
            external.AnimationOnly
                ? SettingsChangeKind.Appearance
                : SettingsChangeKind.General);
        try
        {
            ExternalSnapshotApplied?.Invoke(external.Before, parsed);
        }
        catch (Exception observerException)
        {
            App.Log(
                $"[SettingsService] External snapshot observer threw: " +
                observerException);
        }

        return true;
    }

    /// <summary>
    /// Re-reads settings.json from disk into memory (the settings-host side
    /// of the reload push, batch 3a). Fails closed — corrupt, missing, or
    /// newer-schema files leave the current state untouched. Corrupt-file
    /// quarantine stays the startup load's responsibility.
    /// </summary>
    public async Task<bool> TryReloadFromDiskAsync(bool notifySubscribers = true)
    {
        // A partial reload does not re-read the layout or complete migrations.
        if (_settingsReadIncomplete) return false;
        long reload = Interlocked.Increment(ref _reloadGeneration);
        long generation = Volatile.Read(ref _debounceGeneration);
        if (HasPendingSave || HasUnresolvedPreferenceDraft()) return false;
        SettingsHostPreferences? initial = null;
        if (_persistenceSink is RemoteSettingsPersistenceSink)
        {
            lock (_lock)
                if (_preferences.Negotiated) initial = SettingsHostPreferences.Read(_settings);
        }
        string json;
        try
        {
            if (!File.Exists(_settingsPath))
            {
                return false;
            }

            json = await File.ReadAllTextAsync(_settingsPath);
        }
        catch (Exception ex)
        {
            App.Log($"[SettingsService] Reload read failed: {ex}");
            return false;
        }

        AppSettings? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                json,
                SettingsJsonContext.Default.AppSettings);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }

        if (parsed is null || SnapshotCarriesNullCollections(parsed)) return false;
        var diskFormat = SettingsFileCompatibility.Inspect(json, parsed);
        if (parsed.SchemaVersion > SettingsMigrationPipeline.CurrentSchemaVersion) return false;
        if (diskFormat.NeedsRecovery && !await SettingsFileCompatibility.TryRecoverAsync(_settingsPath, parsed, diskFormat.EarlierPresentation))
            return false;
        if (parsed.SchemaVersion is >= SettingsFileCompatibility.ReaderSchema and < SettingsFileCompatibility.WriterSchema)
            parsed = new SettingsMigrationPipeline().RunMigrationsOnCopy(parsed).Settings;

        // Disk has no session clocks. Pair its protected choices with the
        // resident's matching durable status, without adopting a preview or
        // any other part of the resident's uncommitted in-memory graph.
        (Guid Revision, HostPreferenceStatus State)? observed = null;
        if (initial.HasValue && _persistenceSink is RemoteSettingsPersistenceSink remote)
        {
            if (reload != Volatile.Read(ref _reloadGeneration) || HasPendingSave) return false;
            try { observed = await remote.ReadPreferenceStatusAsync(0); }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
            {
                App.Log($"[SettingsService] Reload status unavailable hr=0x{ex.HResult:X8}");
                return false;
            }
            if (!observed.HasValue) return false;
        }

        lock (_lock)
        {
            // A newer edit or outbound commit can start while the file is
            // being read. Never let a late reload overwrite that edit.
            if (HasPendingSave || HasUnresolvedPreferenceDraft() ||
                generation != Volatile.Read(ref _debounceGeneration) ||
                reload != Volatile.Read(ref _reloadGeneration) ||
                (initial.HasValue && initial.Value != SettingsHostPreferences.Read(_settings)) ||
                !_preferences.TryReloadMirror(parsed, initial, observed)) return false;
            // settings.json never carries the widget-layout domain (the
            // durable pair strips it), so a whole-graph swap here would wipe
            // this process's layout mirror — the feature-enable dictionary
            // included — on every reload push. Keep the current domain; the
            // main process owns it and feature switches travel as commands.
            parsed.WidgetLayout.CopyFrom(_settings.WidgetLayout);
            _settings = parsed;
            _committedStorage = CommittedStorage.Read(parsed);
            _prePreviewSettings = null;
            _settingsSchemaNewerThanBuild = false;
        }

        _lastPersistedSettingsSha256 = TryComputeFileSha256(_settingsPath);

        if (notifySubscribers)
        {
            NotifySettingsChangedSafely(SettingsChangeKind.General);
        }

        return true;
    }

    /// <summary>
    /// Default sink: the pre-split composite commit moved verbatim — the
    /// layout/settings durable pair with fail-closed rollback, running under
    /// the caller's FileWriteLock exactly as before.
    /// </summary>
    private sealed class LocalPersistenceSink : ISettingsPersistenceSink
    {
        public async Task<bool> SaveAsync(SettingsService owner, SettingsPersistenceCommit commit)
        {
            try
            {
                owner._lastCommitIncludedLayout = false;
                owner._lastCommitWroteSettingsFile = false;
                // Layout first when the device store is authoritative: it owns the
                // durable layout state, and a crash between the two commits still
                // leaves a consistent pair (newer layout file plus an older
                // settings file that no longer carries those keys anyway). A file
                // stamped by a NEWER schema than this build understands is never
                // overwritten — the typed slice cannot represent its unknown
                // fields. That read-only stance must be honest: layout mutations
                // made this session cannot persist anywhere, so the save reports
                // failure (and keeps the settings keys) instead of a false
                // success that silently discards the changes.
                bool layoutSaved = true;
                bool layoutCommitted = false;
                string layoutFailureReason = "widget-layout.json commit failed";
                if (owner.Layout.IsAuthoritative && owner._widgetLayoutMerged)
                {
                    // _widgetLayoutMerged, not just IsAuthoritative: the store
                    // flips IsAuthoritative inside its own load, before the
                    // merge lock copies the file data into _settings. A save in
                    // that sub-window would otherwise commit the pre-merge
                    // slice — in the steady state an EMPTY layout — over the
                    // durable widget-layout.json. No writer can reach this
                    // window today (settings-load precedes every saver); the
                    // flag makes that structural instead of incidental.
                    if (owner.Layout.CanWrite)
                    {
                        layoutSaved = await owner.Layout.SaveCheckedAsync(
                            owner.WriteLayoutTempFileAsync);
                        layoutCommitted = layoutSaved;
                        owner._lastCommitIncludedLayout = layoutSaved;
                    }
                    else
                    {
                        layoutSaved = false;
                        layoutFailureReason =
                            $"widget-layout.json schema {owner.Layout.LoadedSchemaVersion} is newer " +
                            "than this build understands; layout changes cannot persist";
                        App.Log($"[SettingsService] Save refused: {layoutFailureReason}");
                    }
                }

                // A host does not own the layout. Reject its private proposal
                // before writing either preference on a layout refusal.
                if (!layoutSaved && commit.IsExternal) return false;

                // Fail-closed: when the layout commit failed, the layout slice
                // exists only in memory — the settings file must keep carrying
                // the keys so the data survives to the next successful save.
                bool stripLayoutKeys = owner.Layout.IsAuthoritative && owner._widgetLayoutMerged && layoutSaved;
                SettingsHostPreferences savedChoices;
                try
                {
                    (var encodedSettings, var extension, savedChoices) =
                        await owner.EncodeSettingsPayloadAsync(stripLayoutKeys, commit, layoutSaved);
                    byte[] currentSettingsSha256 = SHA256.HashData(encodedSettings.WrittenSpan);
                    bool skipSettingsWrite =
                        commit.AllowUnchangedSettingsSkip &&
                        stripLayoutKeys &&
                        owner._lastPersistedSettingsSha256 is { } previousSha256 &&
                        CryptographicOperations.FixedTimeEquals(previousSha256, currentSettingsSha256) &&
                        File.Exists(owner._settingsPath);

                    if (!skipSettingsWrite)
                    {
                        using var pending = await SettingsFileCompatibility.PrepareAsync(owner._settingsPath, extension);
                        if (!pending.CanProject)
                        {
                            // Do not expose an editable legacy view while a stale
                            // authorization is locked. Retain every current field.
                            encodedSettings = SettingsFileCompatibility.NativePayload(encodedSettings, extension!);
                            currentSettingsSha256 = SHA256.HashData(encodedSettings.WrittenSpan);
                        }
                        if (layoutSaved && !commit.IsExternal && !await owner.ValidateExportChangeAsync(savedChoices.ExportRoot))
                            throw new IOException("Export destination changed before commit.");
                        await ResilientJsonStore.SaveAsync(
                            owner._settingsPath,
                            async tempPath =>
                            {
                                await using var stream = new FileStream(
                                    tempPath,
                                    FileMode.Create,
                                    FileAccess.Write,
                                    FileShare.None,
                                    bufferSize: 64 * 1024,
                                    useAsync: true);
                                await stream.WriteAsync(encodedSettings.WrittenMemory);
                                await stream.FlushAsync();
                                Interlocked.Increment(ref owner._settingsFileWriteCount);
                            });
                        owner._lastPersistedSettingsSha256 = currentSettingsSha256;
                        owner._lastCommitWroteSettingsFile = true;
                        await pending.CompleteAsync(owner._settingsPath, extension);
                    }
                }
                catch
                {
                    // The two stores cannot commit atomically, so callers treat
                    // a false result as "nothing persisted". That contract is
                    // only honest if the layout commit is undone too — restore
                    // the layout primary to its pre-commit bytes (held in .bak
                    // by the commit that just ran) so the durable pair stays
                    // consistent instead of pointing half at the new state.
                    if (layoutCommitted)
                    {
                        try
                        {
                            owner.Layout.RevertLastCommit();
                        }
                        catch (Exception revertException)
                        {
                            App.Log(
                                "[SettingsService] Settings commit failed and the " +
                                $"layout rollback failed too: {revertException}");
                        }
                    }

                    throw;
                }
                if (!layoutSaved)
                {
                    // Refusals return false; the caller owns the
                    // PersistenceFailed notification (deep review R13).
                    App.Log($"[SettingsService] Save refused: {layoutFailureReason}");
                    return false;
                }

                if (layoutCommitted) await owner.Layout.CommitLayeredPlacementsAsync();
                owner.RememberCommittedChoices(savedChoices);
                owner.LastPersistenceFailure = null;
                return true;
            }
            catch (Exception ex)
            {
                // The caller's catch reports the failure; keep the detailed
                // reason here.
                App.Log($"[SettingsService] Failed to save settings: {ex}");
                return false;
            }
        }
    }

    private static byte[]? TryComputeFileSha256(string path)
    {
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 16 * 1024);
            return SHA256.HashData(stream);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Encodes the locked settings snapshot into an in-memory buffer so
    /// layout-only commits whose stripped settings.json payload is unchanged
    /// can skip rewriting settings.json altogether. Every normalization
    /// pass and the serialization itself still run under <c>_lock</c> on a
    /// pool thread so one save corresponds to one coherent snapshot.
    /// </summary>
    private Task<(ArrayBufferWriter<byte>, SettingsCompatibilityFields?, SettingsHostPreferences)> EncodeSettingsPayloadAsync(
        bool stripLayoutKeys, SettingsPersistenceCommit commit, bool layoutSaved) => Task.Run(() =>
    {
        var buffer = new ArrayBufferWriter<byte>(16 * 1024);
        SettingsCompatibilityFields? extension = null;
        lock (_lock)
        {
            var graph = commit.IsExternal ? commit.Snapshot : _settings;
            PerformanceSettingsPolicy.Normalize(graph);
            NormalizePresentationSettings(graph);
            NormalizeAppearanceSettings(graph);
            NormalizeFeatureWidgetSettings(graph);
            NormalizeWidgetContentSettings(graph);
            NormalizeWidgetTopologyLayouts(graph);
            if (_widgetLayoutMerged)
            {
                // The organizer normalize may only run against the merged
                // widget topology; during the load's layout-await window the
                // list is empty or legacy and the normalize would disable
                // every enabled rule as a deleted target.
                NormalizeOrganizerSettings(graph);
                ClearRetiredQuickCaptureClipboardFlags(graph);
            }
            NormalizeHotkeySettings(graph);
            NormalizeSearchSettings(graph);
            NormalizeClipboardSettings(graph);
            NormalizeQuickCaptureSettings(graph);
            NormalizeTodoSettings(graph);
            NormalizeWeatherSettings(graph);
            var savedChoices = SettingsHostPreferences.Read(graph);
            bool preserveStorage = !layoutSaved && CommittedStorage.Read(graph) != _committedStorage;
            if (stripLayoutKeys || preserveStorage)
            {
                if (stripLayoutKeys && SettingsFileCompatibility.CanProject(graph))
                    extension = SettingsCompatibilityFields.Capture(graph);
                // Write-time projection: while the layout store owns the
                // device domain, its 11 wire keys are stripped from
                // settings.json without materializing a JsonObject DOM tree.
                WriteSettingsStrippingTopLevelKeys(
                    buffer,
                    graph,
                    SettingsJsonContext.Default.AppSettings,
                    stripLayoutKeys ? WidgetLayoutStore.SettingsWireKeys : null,
                    extension is not null, preserveStorage ? _committedStorage : null);
            }
            else
            {
                using var directWriter = new Utf8JsonWriter(
                    buffer,
                    new JsonWriterOptions { Indented = true });
                SerializeSettingsToWriter(
                    directWriter,
                    graph,
                    SettingsJsonContext.Default.AppSettings);
                directWriter.Flush();
            }
            return (buffer, extension, savedChoices);
        }
    });

    private static void SerializeSettingsToWriter(
        Utf8JsonWriter writer,
        AppSettings settings,
        JsonTypeInfo<AppSettings> typeInfo)
    {
        JsonSerializer.Serialize(writer, settings, typeInfo);
    }

    /// <summary>
    /// Streams the locked layout slice into the device store's temp file,
    /// under the same <c>_lock</c> that gives settings.json its
    /// coherent-snapshot contract — one save commits one consistent pair of
    /// files.
    /// </summary>
    private Task WriteLayoutTempFileAsync(string tempPath) => Task.Run(() =>
    {
        using var stream = new FileStream(
            tempPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            bufferSize: 64 * 1024);
        lock (_lock)
        {
            JsonSerializer.Serialize(
                stream,
                new WidgetLayoutDocument { Layout = _settings.WidgetLayout },
                WidgetLayoutJsonContext.Default.WidgetLayoutDocument);
            Layout.StageLayeredPlacements(_settings.WidgetLayout);
        }

        stream.Flush();
        Interlocked.Increment(ref _layoutFileWriteCount);
    });

    /// <summary>
    /// Save settings with debouncing (waits 1 second after last call before actually saving).
    /// Use this for frequent changes like window drag/resize.
    /// </summary>
    public void SaveDebounced(
        bool notifySubscribers = true,
        SettingsChangeKind changeKind = SettingsChangeKind.General)
    {
        // Some legacy callers still set individual properties directly.
        // Observe them before another edit can replace this debounce.
        lock (_lock) _preferences.ObserveLocal(_settings);
        if (notifySubscribers)
        {
            NotifySettingsChangedSafely(changeKind);
        }

        CancellationTokenSource debounceCts;
        CancellationToken token;
        long generation;
        lock (_debounceLock)
        {
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            debounceCts = new CancellationTokenSource();
            _debounceCts = debounceCts;
            token = debounceCts.Token;
            generation = ++_debounceGeneration;
            Volatile.Write(ref _hasPendingSave, 1);
        }

        Task.Run(async () =>
        {
            bool saved = false;
            try
            {
                await Task.Delay(1000, token);
                if (!token.IsCancellationRequested)
                {
                    saved = await SaveToFileOnlyAsync(allowUnchangedSettingsSkip: true);
                    if (!saved && !token.IsCancellationRequested)
                    {
                        // One bounded retry: a refused or timed-out commit is
                        // usually the peer process being busy, and giving up
                        // after the first attempt left _hasPendingSave latched
                        // forever — every subsequent reload push was skipped
                        // and the mirror silently diverged (batch R9).
                        await Task.Delay(5000, token);
                        if (!token.IsCancellationRequested)
                        {
                            saved = await SaveToFileOnlyAsync(allowUnchangedSettingsSkip: true);
                        }
                    }
                }
            }
            catch (TaskCanceledException) { }
            finally
            {
                FinishSaveAttempt(generation, saved, debounceCts);
            }
        });
    }

    private void NotifySettingsChangedSafely(
        SettingsChangeKind kind = SettingsChangeKind.General)
    {
        lock (_lock)
        {
            LastNotifiedChangeKind = kind;
        }

        Delegate[] handlers = SettingsChanged?.GetInvocationList() ?? [];
        foreach (Action handler in handlers.Cast<Action>())
        {
            try
            {
                handler();
            }
            catch (Exception ex)
            {
                App.Log($"[SettingsService] SettingsChanged observer failed: {ex}");
            }
        }
    }

    private async Task<bool> CommitImmediatelyAsync(bool allowUnchangedSettingsSkip)
    {
        long generation;
        lock (_debounceLock)
        {
            generation = ++_debounceGeneration;
            Volatile.Write(ref _hasPendingSave, 1);
            try
            {
                _debounceCts?.Cancel();
                _debounceCts?.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }

            _debounceCts = null;
        }
        bool saved = false;
        try
        {
            saved = await SaveToFileOnlyAsync(allowUnchangedSettingsSkip);
            return saved;
        }
        finally
        {
            FinishSaveAttempt(generation, saved);
        }
    }

    public void RequestAppearancePreview()
    {
        Interlocked.Increment(ref _reloadGeneration);
        // Dispose the previous CTS to avoid leaking native handles.
        try
        {
            _appearancePreviewCts?.Cancel();
            _appearancePreviewCts?.Dispose();
        }
        catch (ObjectDisposedException) { }
        _appearancePreviewCts = new CancellationTokenSource();
        var token = _appearancePreviewCts.Token;

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(66, token);
                if (!token.IsCancellationRequested)
                {
                    AppearancePreviewChanged?.Invoke();
                }
            }
            catch (TaskCanceledException) { }
            // Do NOT dispose the CTS here — same rationale as SaveDebounced.
        });
    }

    public bool LastAppearancePreviewWasAnimationOnly { get; private set; }

    public void NotifyAppearancePreviewNow()
    {
        Interlocked.Increment(ref _reloadGeneration);
        _appearancePreviewCts?.Cancel();
        LastAppearancePreviewWasAnimationOnly = false;
        AppearancePreviewChanged?.Invoke();
    }

    public void NotifyWidgetAnimationSettingsChangedNow()
    {
        Interlocked.Increment(ref _reloadGeneration);
        _appearancePreviewCts?.Cancel();
        LastAppearancePreviewWasAnimationOnly = true;
        try
        {
            AppearancePreviewChanged?.Invoke();
        }
        finally
        {
            LastAppearancePreviewWasAnimationOnly = false;
        }
    }

    /// <summary>
    /// Applies an appearance-only preview payload from the settings host
    /// (batch 3d follow-up): swap the in-memory graph exactly like
    /// ApplyExternalSnapshotAsync (same preservation rules), then broadcast
    /// the PREVIEW channel only — no durable write, no SettingsChanged. The
    /// real save still happens when the host commits the snapshot, so a
    /// slider drag streams previews at IPC latency instead of riding the
    /// debounced snapshot+apply chain.
    /// </summary>
    public bool ApplyExternalAppearancePreview(string settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson))
        {
            return false;
        }

        AppSettings? parsed;
        try
        {
            parsed = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(
                settingsJson,
                SettingsJsonContext.Default.AppSettings);
        }
        catch (System.Text.Json.JsonException ex)
        {
            App.Log($"[SettingsService] External preview parse failed: {ex}");
            return false;
        }

        if (parsed is null) return false;
        var format = SettingsFileCompatibility.Inspect(settingsJson, parsed);
        if (_settingsSchemaNewerThanBuild || _settingsReadIncomplete || format.LegacyRewrite ||
            parsed.SchemaVersion > SettingsMigrationPipeline.CurrentSchemaVersion ||
            SnapshotCarriesNullCollections(parsed))
        {
            return false;
        }

        bool onlyAnimationChanged;
        lock (_lock)
        {
            // Same ownership rules as the commit path: a preview payload
            // serialized from stale host memory must not roll main-owned
            // state back — and since the preview swap makes the stale
            // graph live, the NEXT durable save from any source would
            // persist the rollback (deep review R13 unified the two
            // previously hand-copied preserve lists).
            PreserveMainOwnedState(_settings, parsed, preservePresentation: format.EarlierPresentation);
            _prePreviewSettings ??= _settings;
            onlyAnimationChanged =
                HasAnyWidgetAnimationDifference(_settings, parsed) &&
                IsUnchangedOutsideWidgetAnimation(_settings, parsed);
            _settings = parsed;
            _settingsSchemaNewerThanBuild = false;
        }

        _appearancePreviewCts?.Cancel();
        if (!onlyAnimationChanged)
        {
            LastAppearancePreviewWasAnimationOnly = false;
            AppearancePreviewChanged?.Invoke();
        }
        return true;
    }

    private static bool HasAnyWidgetAnimationDifference(AppSettings before, AppSettings parsed)
    {
        WidgetShellSettingsSlice a = before.WidgetShell;
        WidgetShellSettingsSlice b = parsed.WidgetShell;
        return !string.Equals(a.WidgetAnimationEffect, b.WidgetAnimationEffect, StringComparison.Ordinal) ||
               !string.Equals(a.WidgetAnimationSpeed, b.WidgetAnimationSpeed, StringComparison.Ordinal) ||
               !string.Equals(a.WidgetAnimationSlideDirection, b.WidgetAnimationSlideDirection, StringComparison.Ordinal) ||
               !string.Equals(a.WidgetAnimationEasingIntensity, b.WidgetAnimationEasingIntensity, StringComparison.Ordinal) ||
               a.WidgetAnimationStaggerEnabled != b.WidgetAnimationStaggerEnabled;
    }

    private static bool IsUnchangedOutsideWidgetAnimation(AppSettings before, AppSettings parsed)
    {
        WidgetShellSettingsSlice shell = before.WidgetShell;
        string origEffect = shell.WidgetAnimationEffect;
        string origSpeed = shell.WidgetAnimationSpeed;
        string origDirection = shell.WidgetAnimationSlideDirection;
        string origEasing = shell.WidgetAnimationEasingIntensity;
        bool origStagger = shell.WidgetAnimationStaggerEnabled;
        try
        {
            shell.WidgetAnimationEffect = parsed.WidgetShell.WidgetAnimationEffect;
            shell.WidgetAnimationSpeed = parsed.WidgetShell.WidgetAnimationSpeed;
            shell.WidgetAnimationSlideDirection = parsed.WidgetShell.WidgetAnimationSlideDirection;
            shell.WidgetAnimationEasingIntensity = parsed.WidgetShell.WidgetAnimationEasingIntensity;
            shell.WidgetAnimationStaggerEnabled = parsed.WidgetShell.WidgetAnimationStaggerEnabled;

            return string.Equals(
                SerializeSettingsSnapshot(before),
                SerializeSettingsSnapshot(parsed),
                StringComparison.Ordinal);
        }
        finally
        {
            shell.WidgetAnimationEffect = origEffect;
            shell.WidgetAnimationSpeed = origSpeed;
            shell.WidgetAnimationSlideDirection = origDirection;
            shell.WidgetAnimationEasingIntensity = origEasing;
            shell.WidgetAnimationStaggerEnabled = origStagger;
        }
    }

    /// <summary>
    /// Ownership rules applied when swapping in an <see cref="AppSettings"/>
    /// graph serialized by the settings host — used by both the durable
    /// commit path (<see cref="ApplyExternalSnapshotAsync"/>) and the
    /// appearance preview path (<see cref="ApplyExternalAppearancePreview"/>).
    /// Everything the MAIN process authors must survive the swap, because
    /// the host's copy is stale-or-equal for those fields. Callers hold
    /// <c>_lock</c> and discard the <paramref name="before"/> graph right
    /// after the swap (collection reference-sharing relies on that).
    /// </summary>
    private static void PreserveMainOwnedState(AppSettings before, AppSettings parsed,
        SettingsHostEdits? edits = null, HostPreferenceStatus? staged = null,
        HostPreferenceVersions current = default, bool preservePresentation = false)
    {
        // A previous settings process has no controls for the new fields.
        // Preserve the live values under the owner lock, never consult disk for IPC.
        if (preservePresentation) SettingsCompatibilityFields.Capture(before).RestorePresentation(parsed);
        // A mirror cannot lower the writer version of the resident graph.
        parsed.SchemaVersion = Math.Max(before.SchemaVersion, parsed.SchemaVersion);
        // Runtime markers, auto-start, onboarding, layout, backup, managed-storage root/shortcut,
        // Everything probe path, search popup custom bounds, and capsule placements are authored by
        // the MAIN process; host-side snapshot commits carry stale-or-equal copies and must not rewind them.
        parsed.LastUpdateCheckAt = before.LastUpdateCheckAt >= parsed.LastUpdateCheckAt
            ? before.LastUpdateCheckAt
            : (parsed.LastUpdateCheckAt ?? before.LastUpdateCheckAt);
        parsed.LastRunVersion = before.LastRunVersion;
        parsed.HasResolvedInitialFileWidgetSetup = before.HasResolvedInitialFileWidgetSetup;
        parsed.Core.AutoStart = before.Core.AutoStart;
        parsed.Core.AutoStartMode = before.Core.AutoStartMode;
        parsed.Core.AutoStartPreference = before.Core.AutoStartPreference;
        parsed.Core.AutoStartDefaultApplied = before.Core.AutoStartDefaultApplied;
        parsed.FullyElevatedNoticeAcknowledgedUtcTicks = before.FullyElevatedNoticeAcknowledgedUtcTicks;
        parsed.HasCompletedOnboarding = before.HasCompletedOnboarding;
        parsed.CompletedOnboardingVersion = before.CompletedOnboardingVersion;
        parsed.OnboardingStepIndex = before.OnboardingStepIndex;
        parsed.WidgetLayout.CopyFrom(before.WidgetLayout);
        parsed.Backup.CopyFrom(before.Backup);
        parsed.CloudBackup.CopyFrom(before.CloudBackup);
        parsed.FileWidget.DefaultManagedStorageRootPath = before.FileWidget.DefaultManagedStorageRootPath;
        parsed.FileWidget.ManagedStorageDesktopShortcutEnabled = before.FileWidget.ManagedStorageDesktopShortcutEnabled;
        parsed.FileWidget.ManagedStorageDesktopShortcutPath = before.FileWidget.ManagedStorageDesktopShortcutPath;
        SettingsHostEdits.PreserveCurrentChoices(SettingsHostPreferences.Read(before), parsed, edits, staged, current);
        parsed.Search.SearchEverythingExecutablePath = before.Search.SearchEverythingExecutablePath;
        parsed.Search.SearchPopupCustomX = before.Search.SearchPopupCustomX;
        parsed.Search.SearchPopupCustomY = before.Search.SearchPopupCustomY;
        parsed.Search.SearchPopupCustomWidth = before.Search.SearchPopupCustomWidth;
        parsed.Search.SearchPopupCustomHeight = before.Search.SearchPopupCustomHeight;
        parsed.QuickCapture.LastQuickCaptureFileWidgetId = before.QuickCapture.LastQuickCaptureFileWidgetId;
        parsed.WidgetShell.WidgetCapsuleBarOrder = before.WidgetShell.WidgetCapsuleBarOrder;
        parsed.WidgetShell.WidgetCapsuleFreePlacements = before.WidgetShell.WidgetCapsuleFreePlacements;
    }

    /// <summary>
    /// Update a widget's configuration. If the widget doesn't exist, it will be added.
    /// </summary>
    public void UpdateWidget(WidgetConfig config, bool notifySubscribers = true)
    {
        lock (_lock)
        {
            if (_settings.DeletedWidgetIds.Contains(config.Id))
            {
                return;
            }

            var existing = _settings.Widgets.FindIndex(w => w.Id == config.Id);
            if (existing >= 0)
                _settings.Widgets[existing] = config;
            else
                _settings.Widgets.Add(config);
        }
        SaveDebounced(notifySubscribers);
    }

    public void UpdateWidgetsBatch(
        IEnumerable<WidgetConfig> configs,
        bool notifySubscribers = true)
    {
        ArgumentNullException.ThrowIfNull(configs);
        WidgetConfig[] distinctConfigs = configs
            .Where(config => config is not null)
            .GroupBy(config => config.Id, StringComparer.Ordinal)
            .Select(group => group.Last())
            .ToArray();
        if (distinctConfigs.Length == 0)
        {
            return;
        }

        lock (_lock)
        {
            foreach (WidgetConfig config in distinctConfigs)
            {
                if (_settings.DeletedWidgetIds.Contains(config.Id))
                {
                    continue;
                }

                int existing = _settings.Widgets.FindIndex(widget => widget.Id == config.Id);
                if (existing >= 0)
                {
                    _settings.Widgets[existing] = config;
                }
                else
                {
                    _settings.Widgets.Add(config);
                }
            }
        }

        SaveDebounced(notifySubscribers);
    }

    /// <summary>
    /// Remove a widget configuration.
    /// </summary>
    public void RemoveWidget(string widgetId)
    {
        lock (_lock)
        {
            if (!_settings.DeletedWidgetIds.Contains(widgetId))
            {
                _settings.DeletedWidgetIds.Add(widgetId);
            }

            _settings.Widgets.RemoveAll(w => w.Id == widgetId);
        }
        SaveDebounced();
    }

    public void RemoveWidgetImmediate(string widgetId)
    {
        lock (_lock)
        {
            if (!_settings.DeletedWidgetIds.Contains(widgetId))
            {
                _settings.DeletedWidgetIds.Add(widgetId);
            }

            _settings.Widgets.RemoveAll(w => w.Id == widgetId);
        }
    }

    /// <summary>
    /// Downgrades pins that lost their bound monitor id (hand-edited settings,
    /// partial migration) back to the legacy unbound chain so resolution can
    /// never dead-end on an empty reference. Internal for direct policy tests.
    /// </summary>
    internal static void NormalizeScreenBindings(AppSettings settings)
    {
        foreach (WidgetConfig widget in settings.Widgets)
        {
            if (widget.ScreenBindingMode == WidgetScreenBindingMode.Pinned &&
                string.IsNullOrWhiteSpace(widget.BoundScreenId))
            {
                widget.ScreenBindingMode = WidgetScreenBindingMode.Unbound;
                widget.BoundScreenId = null;
            }
        }

        foreach (WidgetGroupConfig group in settings.WidgetGroups)
        {
            if (group.ScreenBindingMode == WidgetScreenBindingMode.Pinned &&
                string.IsNullOrWhiteSpace(group.BoundScreenId))
            {
                group.ScreenBindingMode = WidgetScreenBindingMode.Unbound;
                group.BoundScreenId = null;
            }
        }

        settings.WidgetNewPlacementTarget = NormalizeWidgetNewPlacementTarget(
            settings.WidgetNewPlacementTarget);
        settings.WidgetDisplayDisconnectBehavior = NormalizeWidgetDisplayDisconnectBehavior(
            settings.WidgetDisplayDisconnectBehavior);
        settings.WidgetLayout.WidgetDisplayScalingMode = NormalizeWidgetDisplayScalingMode(
            settings.WidgetLayout.WidgetDisplayScalingMode);
    }

    public const string WidgetNewPlacementCursorDisplay = "CursorDisplay";
    public const string WidgetNewPlacementMainDisplay = "MainDisplay";
    public const string WidgetNewPlacementSpecificDisplay = "SpecificDisplay";

    public static string NormalizeWidgetNewPlacementTarget(string? value)
    {
        return value switch
        {
            WidgetNewPlacementMainDisplay => WidgetNewPlacementMainDisplay,
            WidgetNewPlacementSpecificDisplay => WidgetNewPlacementSpecificDisplay,
            _ => WidgetNewPlacementCursorDisplay
        };
    }

    public const string WidgetDisplayDisconnectMoveToRemaining = "MoveToRemaining";
    public const string WidgetDisplayDisconnectCollapseToCapsule = "CollapseToCapsule";

    public static string NormalizeWidgetDisplayDisconnectBehavior(string? value)
    {
        return string.Equals(value, WidgetDisplayDisconnectCollapseToCapsule)
            ? WidgetDisplayDisconnectCollapseToCapsule
            : WidgetDisplayDisconnectMoveToRemaining;
    }

    public const string WidgetDisplayScalingFixedSize = "FixedSize";
    public const string WidgetDisplayScalingElasticScale = "ElasticScale";

    public static string NormalizeWidgetDisplayScalingMode(string? value)
    {
        return string.Equals(value, WidgetDisplayScalingElasticScale, StringComparison.Ordinal)
            ? WidgetDisplayScalingElasticScale
            : WidgetDisplayScalingFixedSize;
    }

    private static bool NormalizeWidgetTopologyLayouts(AppSettings settings)
    {
        bool changed = false;
        if (settings.WidgetTopologyLayouts is null)
        {
            settings.WidgetTopologyLayouts = [];
            settings.ActiveWidgetTopologyKey = null;
            NormalizeScreenBindings(settings);
            return true;
        }

        NormalizeScreenBindings(settings);
        foreach (string invalidKey in settings.WidgetTopologyLayouts
                     .Where(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
                     .Select(pair => pair.Key)
                     .ToList())
        {
            changed |= settings.WidgetTopologyLayouts.Remove(invalidKey);
        }

        foreach ((string key, WidgetTopologyLayoutProfile profile) in settings.WidgetTopologyLayouts)
        {
            if (profile.Version != WidgetTopologyLayoutProfile.CurrentVersion)
            {
                WidgetTopologyLayoutService.UpgradeProfile(key, profile, settings.WidgetLayout.ActiveWidgetTopologyKey);
                profile.Version = WidgetTopologyLayoutProfile.CurrentVersion;
                changed = true;
            }

            if (profile.Monitors is null)
            {
                profile.Monitors = [];
                changed = true;
            }

            if (profile.Surfaces is null)
            {
                profile.Surfaces = [];
                changed = true;
            }

            foreach (string invalidSurfaceId in profile.Surfaces
                         .Where(pair => string.IsNullOrWhiteSpace(pair.Key) || pair.Value is null)
                         .Select(pair => pair.Key)
                         .ToList())
            {
                changed |= profile.Surfaces.Remove(invalidSurfaceId);
            }
        }

        while (settings.WidgetTopologyLayouts.Count > WidgetTopologyLayoutService.MaximumRetainedProfiles)
        {
            string? oldest = settings.WidgetTopologyLayouts
                .Where(pair => !string.Equals(
                    pair.Key,
                    settings.ActiveWidgetTopologyKey,
                    StringComparison.Ordinal))
                .OrderBy(pair => pair.Value.LastUsedAtUtc)
                .Select(pair => pair.Key)
                .FirstOrDefault();
            if (oldest is null)
            {
                break;
            }

            changed |= settings.WidgetTopologyLayouts.Remove(oldest);
        }

        if (!string.IsNullOrWhiteSpace(settings.ActiveWidgetTopologyKey) &&
            !settings.WidgetTopologyLayouts.ContainsKey(settings.ActiveWidgetTopologyKey))
        {
            settings.ActiveWidgetTopologyKey = null;
            changed = true;
        }

        return changed;
    }

    private static bool NormalizePresentationSettings(AppSettings settings)
    {
        bool changed = false;

        double normalizedWidgetOpacity = double.IsFinite(settings.WidgetOpacity)
            ? Math.Clamp(settings.WidgetOpacity, MinWidgetOpacity, MaxWidgetOpacity)
            : DefaultWidgetOpacity;
        if (Math.Abs(settings.WidgetOpacity - normalizedWidgetOpacity) > 0.0001)
        {
            settings.WidgetOpacity = normalizedWidgetOpacity;
            changed = true;
        }

        if (settings.WidgetCornerPreference is not (
            WidgetCornerPreferenceSquare or
            WidgetCornerPreferenceSmall or
            WidgetCornerPreferenceRound or
            WidgetCornerPreferenceLarge))
        {
            settings.WidgetCornerPreference = WidgetCornerPreferenceRound;
            changed = true;
        }

        if (settings.WidgetMaterialType is not (
            WidgetMaterialTypeMica or
            WidgetMaterialTypeMicaAlt or
            WidgetMaterialTypeAcrylic or
            WidgetMaterialTypeAcrylicBase or
            WidgetMaterialTypeSolid))
        {
            // Migrate legacy "Auto" to "Acrylic"
            if (settings.WidgetMaterialType == "Auto")
            {
                settings.WidgetMaterialType = WidgetMaterialTypeAcrylic;
            }
            else
            {
                settings.WidgetMaterialType = WidgetMaterialTypeAcrylic;
            }
            changed = true;
        }

        double normalizedMaterialIntensity = double.IsFinite(settings.WidgetMaterialIntensity)
            ? Math.Clamp(
                settings.WidgetMaterialIntensity,
                MinWidgetMaterialIntensity,
                MaxWidgetMaterialIntensity)
            : DefaultWidgetMaterialIntensity;
        if (Math.Abs(settings.WidgetMaterialIntensity - normalizedMaterialIntensity) > 0.0001)
        {
            settings.WidgetMaterialIntensity = normalizedMaterialIntensity;
            changed = true;
        }

        changed |= WidgetForegroundSettings.NormalizeGlobal(settings);
        var widgetShell = settings.WidgetShell;
        if (MicaSourceKinds.Stored(widgetShell.WidgetMicaSource) != widgetShell.WidgetMicaSource)
        {
            widgetShell.WidgetMicaSource = null;
            changed = true;
        }
        changed |= WidgetBackgroundCustomization.NormalizeGlobal(settings);

        if (settings.WidgetBorderColorMode is not (
            WidgetBorderColorModeNeutral or
            WidgetBorderColorModeAccent or
            WidgetBorderColorModeNone))
        {
            settings.WidgetBorderColorMode = WidgetBorderColorModeNeutral;
            changed = true;
        }

        if (settings.WidgetBorderStyle is not (
            WidgetBorderStyleThin or
            WidgetBorderStyleMedium or
            WidgetBorderStyleThick))
        {
            if (settings.WidgetBorderStyle == WidgetBorderStyleNone)
            {
                settings.WidgetBorderColorMode = WidgetBorderColorModeNone;
            }

            settings.WidgetBorderStyle = WidgetBorderStyleThin;
            changed = true;
        }

        WidgetShellSettingsSlice animationShell = settings.WidgetShell;
        string normalizedAnimationDirection = Contracts.WidgetAnimationKinds.NormalizeSlideDirectionForEffect(
            animationShell.WidgetAnimationEffect,
            animationShell.WidgetAnimationSlideDirection);
        string normalizedAnimationEffect = Contracts.WidgetAnimationKinds.NormalizeEffect(
            animationShell.WidgetAnimationEffect);
        string normalizedAnimationSpeed = Contracts.WidgetAnimationKinds.NormalizeSpeed(
            animationShell.WidgetAnimationSpeed);
        string normalizedAnimationEasing = Contracts.WidgetAnimationKinds.NormalizeEasingIntensity(
            animationShell.WidgetAnimationEasingIntensity);

        if (!string.Equals(animationShell.WidgetAnimationEffect, normalizedAnimationEffect, StringComparison.Ordinal))
        {
            animationShell.WidgetAnimationEffect = normalizedAnimationEffect;
            changed = true;
        }

        if (!string.Equals(animationShell.WidgetAnimationSpeed, normalizedAnimationSpeed, StringComparison.Ordinal))
        {
            animationShell.WidgetAnimationSpeed = normalizedAnimationSpeed;
            changed = true;
        }

        if (!string.Equals(animationShell.WidgetAnimationSlideDirection, normalizedAnimationDirection, StringComparison.Ordinal))
        {
            animationShell.WidgetAnimationSlideDirection = normalizedAnimationDirection;
            changed = true;
        }

        if (!string.Equals(animationShell.WidgetAnimationEasingIntensity, normalizedAnimationEasing, StringComparison.Ordinal))
        {
            animationShell.WidgetAnimationEasingIntensity = normalizedAnimationEasing;
            changed = true;
        }

        string normalizedLayerMode = NormalizeWidgetLayerModeSetting(settings.WidgetLayerMode);
        if (!string.Equals(settings.WidgetLayerMode, normalizedLayerMode, StringComparison.Ordinal))
        {
            settings.WidgetLayerMode = normalizedLayerMode;
            changed = true;
        }

        string normalizedClickRaiseScope = NormalizeDynamicClickRaiseScopeSetting(
            settings.WidgetShell.DynamicClickRaiseScope);
        if (!string.Equals(
                settings.WidgetShell.DynamicClickRaiseScope,
                normalizedClickRaiseScope,
                StringComparison.Ordinal))
        {
            settings.WidgetShell.DynamicClickRaiseScope = normalizedClickRaiseScope;
            changed = true;
        }

        string normalizedDisplayChrome = NormalizeWidgetChromeModeSetting(
            settings.DisplayWidgetChromeMode,
            WidgetChromeMode.Overlay);
        if (!string.Equals(settings.DisplayWidgetChromeMode, normalizedDisplayChrome, StringComparison.Ordinal))
        {
            settings.DisplayWidgetChromeMode = normalizedDisplayChrome;
            changed = true;
        }

        string normalizedInteractiveChrome = NormalizeWidgetChromeModeSetting(
            settings.InteractiveWidgetChromeMode,
            WidgetChromeMode.Standard);
        if (!string.Equals(settings.InteractiveWidgetChromeMode, normalizedInteractiveChrome, StringComparison.Ordinal))
        {
            settings.InteractiveWidgetChromeMode = normalizedInteractiveChrome;
            changed = true;
        }

        string normalizedCollapseBehavior = NormalizeWidgetCollapseBehavior(settings.WidgetCollapseBehavior);
        if (settings.WidgetCompactSettingsVersion < 2)
        {
            // Before version 2, the enable switch was the real gate and the
            // stored behavior was ignored while it was off. Fold that legacy
            // combination into the new single three-state default.
            normalizedCollapseBehavior = settings.LegacyWidgetCapsuleModeEnabled.GetValueOrDefault()
                ? normalizedCollapseBehavior == WidgetCollapseBehaviorExpanded
                    ? WidgetCollapseBehaviorClick
                    : normalizedCollapseBehavior
                : WidgetCollapseBehaviorExpanded;
        }
        if (!string.Equals(settings.WidgetCollapseBehavior, normalizedCollapseBehavior, StringComparison.Ordinal))
        {
            settings.WidgetCollapseBehavior = normalizedCollapseBehavior;
            changed = true;
        }

        if (settings.LegacyWidgetCapsuleModeEnabled is not null)
        {
            settings.LegacyWidgetCapsuleModeEnabled = null;
            changed = true;
        }

        string normalizedCompactWidthMode = NormalizeWidgetCompactWidthMode(
            settings.WidgetCompactWidthMode);
        if (!string.Equals(
                settings.WidgetCompactWidthMode,
                normalizedCompactWidthMode,
                StringComparison.Ordinal))
        {
            settings.WidgetCompactWidthMode = normalizedCompactWidthMode;
            changed = true;
        }

        string normalizedCompactExpansionDirection = NormalizeWidgetCompactExpansionDirection(
            settings.WidgetCompactExpansionDirection);
        if (!string.Equals(
                settings.WidgetCompactExpansionDirection,
                normalizedCompactExpansionDirection,
                StringComparison.Ordinal))
        {
            settings.WidgetCompactExpansionDirection = normalizedCompactExpansionDirection;
            changed = true;
        }

        string? legacyCapsuleArrangement = settings.WidgetCapsuleArrangementMode;
        string normalizedCapsuleArrangement = NormalizeWidgetCapsuleArrangementMode(
            legacyCapsuleArrangement);
        if (!string.Equals(
                settings.WidgetCapsuleArrangementMode,
                normalizedCapsuleArrangement,
                StringComparison.Ordinal))
        {
            settings.WidgetCapsuleArrangementMode = normalizedCapsuleArrangement;
            changed = true;
        }

        if (string.Equals(
                legacyCapsuleArrangement,
                WidgetCapsuleArrangementHorizontal,
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                legacyCapsuleArrangement,
                WidgetCapsuleArrangementVertical,
                StringComparison.OrdinalIgnoreCase))
        {
            settings.WidgetCapsuleBarDirection = string.Equals(
                legacyCapsuleArrangement,
                WidgetCapsuleArrangementVertical,
                StringComparison.OrdinalIgnoreCase)
                    ? WidgetCapsuleBarDirectionVertical
                    : WidgetCapsuleBarDirectionHorizontal;
            settings.WidgetCapsuleBarOrder = [];
            changed = true;
        }

        string normalizedCapsulePlacement = NormalizeWidgetCapsuleBarPlacement(
            settings.WidgetCapsuleBarPlacement);
        if (!string.Equals(
                settings.WidgetCapsuleBarPlacement,
                normalizedCapsulePlacement,
                StringComparison.Ordinal))
        {
            settings.WidgetCapsuleBarPlacement = normalizedCapsulePlacement;
            changed = true;
        }

        string normalizedCapsuleDirection = NormalizeWidgetCapsuleBarDirection(
            settings.WidgetCapsuleBarDirection);
        if (!string.Equals(
                settings.WidgetCapsuleBarDirection,
                normalizedCapsuleDirection,
                StringComparison.Ordinal))
        {
            settings.WidgetCapsuleBarDirection = normalizedCapsuleDirection;
            changed = true;
        }

        double normalizedCapsuleSpacing = NormalizeWidgetCapsuleBarSpacing(
            settings.WidgetCapsuleBarSpacing);
        if (!NearlyEqual(settings.WidgetCapsuleBarSpacing, normalizedCapsuleSpacing))
        {
            settings.WidgetCapsuleBarSpacing = normalizedCapsuleSpacing;
            changed = true;
        }

        double normalizedWidgetSnapSpacing = NormalizeWidgetSnapSpacing(
            settings.WidgetSnapSpacing);
        if (!NearlyEqual(settings.WidgetSnapSpacing, normalizedWidgetSnapSpacing))
        {
            settings.WidgetSnapSpacing = normalizedWidgetSnapSpacing;
            changed = true;
        }

        if (settings.WidgetCapsuleBarOrder is null)
        {
            settings.WidgetCapsuleBarOrder = [];
            changed = true;
        }
        else
        {
            List<string> normalizedOrder = settings.WidgetCapsuleBarOrder
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (!settings.WidgetCapsuleBarOrder.SequenceEqual(normalizedOrder, StringComparer.Ordinal))
            {
                settings.WidgetCapsuleBarOrder = normalizedOrder;
                changed = true;
            }
        }

        if (settings.WidgetCapsuleFreePlacements is null)
        {
            settings.WidgetCapsuleFreePlacements = [];
            changed = true;
        }
        else
        {
            foreach (string invalidId in settings.WidgetCapsuleFreePlacements
                         .Where(entry => string.IsNullOrWhiteSpace(entry.Key) || entry.Value is null)
                         .Select(entry => entry.Key)
                         .ToList())
            {
                settings.WidgetCapsuleFreePlacements.Remove(invalidId);
                changed = true;
            }
        }

        string normalizedCollapsedStyle = NormalizeWidgetCollapsedStyle(settings.WidgetCollapsedStyle);
        if (!string.Equals(settings.WidgetCollapsedStyle, normalizedCollapsedStyle, StringComparison.Ordinal))
        {
            settings.WidgetCollapsedStyle = normalizedCollapsedStyle;
            changed = true;
        }

        if (settings.WidgetCompactSettingsVersion < 1)
        {
            settings.WidgetCompactContentMode = normalizedCollapsedStyle switch
            {
                WidgetCollapsedStyleMinimal => WidgetCompactContentModeMinimal,
                WidgetCollapsedStyleSmart => WidgetCompactContentModeSmart,
                _ => WidgetCompactContentModeSummary
            };
            changed = true;
        }

        if (settings.WidgetCompactSettingsVersion < CurrentWidgetCompactSettingsVersion)
        {
            settings.WidgetCompactSettingsVersion = CurrentWidgetCompactSettingsVersion;
            changed = true;
        }

        string normalizedCompactContentMode = NormalizeWidgetCompactContentMode(
            settings.WidgetCompactContentMode);
        if (!string.Equals(settings.WidgetCompactContentMode, normalizedCompactContentMode, StringComparison.Ordinal))
        {
            settings.WidgetCompactContentMode = normalizedCompactContentMode;
            changed = true;
        }

        string normalizedCompactAnimation = NormalizeWidgetCompactAnimationEffect(settings.WidgetCompactAnimationEffect);
        if (!string.Equals(settings.WidgetCompactAnimationEffect, normalizedCompactAnimation, StringComparison.Ordinal))
        {
            settings.WidgetCompactAnimationEffect = normalizedCompactAnimation;
            changed = true;
        }

        int normalizedCompactDuration = NormalizeWidgetCompactAnimationDurationMs(settings.WidgetCompactAnimationDurationMs);
        if (settings.WidgetCompactAnimationDurationMs != normalizedCompactDuration)
        {
            settings.WidgetCompactAnimationDurationMs = normalizedCompactDuration;
            changed = true;
        }

        int normalizedCompactExpandDelay = NormalizeWidgetCompactExpandDelayMs(settings.WidgetCompactExpandDelayMs);
        if (settings.WidgetCompactExpandDelayMs != normalizedCompactExpandDelay)
        {
            settings.WidgetCompactExpandDelayMs = normalizedCompactExpandDelay;
            changed = true;
        }

        int normalizedCompactCollapseDelay = NormalizeWidgetCompactCollapseDelayMs(settings.WidgetCompactCollapseDelayMs);
        if (settings.WidgetCompactCollapseDelayMs != normalizedCompactCollapseDelay)
        {
            settings.WidgetCompactCollapseDelayMs = normalizedCompactCollapseDelay;
            changed = true;
        }

        string normalizedCompactMediaCorner = NormalizeWidgetCompactMediaCornerMode(settings.WidgetCompactMediaCornerMode);
        if (!string.Equals(settings.WidgetCompactMediaCornerMode, normalizedCompactMediaCorner, StringComparison.Ordinal))
        {
            settings.WidgetCompactMediaCornerMode = normalizedCompactMediaCorner;
            changed = true;
        }

        changed |= WidgetTitleStyle.Normalize(settings.WidgetShell);
        string normalizedTitleIconMode = NormalizeWidgetTitleIconModeSetting(settings.WidgetTitleIconMode);
        if (!string.Equals(settings.WidgetTitleIconMode, normalizedTitleIconMode, StringComparison.Ordinal))
        {
            settings.WidgetTitleIconMode = normalizedTitleIconMode;
            changed = true;
        }

        string normalizedHoverActions = NormalizeWidgetHoverButtonActions(settings.WidgetHoverButtonActions);
        if (!string.Equals(settings.WidgetHoverButtonActions, normalizedHoverActions, StringComparison.Ordinal))
        {
            settings.WidgetHoverButtonActions = normalizedHoverActions;
            changed = true;
        }

        double normalizedIconSize = NormalizeIconSize(settings.IconSize);
        if (Math.Abs(settings.IconSize - normalizedIconSize) > 0.0001)
        {
            settings.IconSize = normalizedIconSize;
            changed = true;
        }

        double normalizedTextSize = NormalizeTextSize(settings.TextSize);
        if (Math.Abs(settings.TextSize - normalizedTextSize) > 0.0001)
        {
            settings.TextSize = normalizedTextSize;
            changed = true;
        }

        changed |= NormalizeOptionalTextSize(
            settings.QuickCaptureListTextSize,
            value => settings.QuickCaptureListTextSize = value);
        changed |= NormalizeOptionalTextSize(
            settings.QuickCaptureContentTextSize,
            value => settings.QuickCaptureContentTextSize = value);
        changed |= NormalizeOptionalTextSize(
            settings.TodoListTextSize,
            value => settings.TodoListTextSize = value);
        changed |= NormalizeOptionalTextSize(
            settings.TodoContentTextSize,
            value => settings.TodoContentTextSize = value);

        double legacyLayoutDensityScale = settings.LayoutDensityScale;
        if (!double.IsFinite(legacyLayoutDensityScale))
        {
            legacyLayoutDensityScale = DefaultLayoutDensityScale;
        }

        double normalizedLayoutDensityScale = Math.Clamp(legacyLayoutDensityScale, MinLayoutDensityScale, MaxLayoutDensityScale);
        if (Math.Abs(settings.LayoutDensityScale - normalizedLayoutDensityScale) > 0.0001)
        {
            settings.LayoutDensityScale = normalizedLayoutDensityScale;
            changed = true;
        }

        double normalizedHorizontalSpacingScale = NormalizeScale(
            settings.HorizontalSpacingScale,
            DefaultHorizontalSpacingScale,
            MinSpacingScale,
            MaxSpacingScale);
        double normalizedVerticalSpacingScale = NormalizeScale(
            settings.VerticalSpacingScale,
            DefaultVerticalSpacingScale,
            MinSpacingScale,
            MaxSpacingScale);
        double normalizedFileNameWidthScale = NormalizeScale(
            settings.FileNameWidthScale,
            DefaultFileNameWidthScale,
            MinSpacingScale,
            MaxSpacingScale);

        if (Math.Abs(settings.HorizontalSpacingScale - normalizedHorizontalSpacingScale) > 0.0001)
        {
            settings.HorizontalSpacingScale = normalizedHorizontalSpacingScale;
            changed = true;
        }

        if (Math.Abs(settings.VerticalSpacingScale - normalizedVerticalSpacingScale) > 0.0001)
        {
            settings.VerticalSpacingScale = normalizedVerticalSpacingScale;
            changed = true;
        }

        if (Math.Abs(settings.FileNameWidthScale - normalizedFileNameWidthScale) > 0.0001)
        {
            settings.FileNameWidthScale = normalizedFileNameWidthScale;
            changed = true;
        }

        int normalizedFileNameLineCount = NormalizeFileNameLineCount(settings.FileNameLineCount);
        if (settings.FileNameLineCount != normalizedFileNameLineCount)
        {
            settings.FileNameLineCount = normalizedFileNameLineCount;
            changed = true;
        }

        changed |= FileIconProfileMigration.Normalize(settings);
        string resolvedLayoutDensity = settings.LayoutDensity == LayoutDensityCustom
            ? LayoutDensityCustom
            : ResolveLayoutDensityPreset(settings);
        if (!string.Equals(settings.LayoutDensity, resolvedLayoutDensity, StringComparison.Ordinal))
        {
            settings.LayoutDensity = resolvedLayoutDensity;
            changed = true;
        }

        string normalizedMusicDisplayMode = NormalizeMusicDisplayMode(settings.MusicDisplayMode);
        if (!string.Equals(settings.MusicDisplayMode, normalizedMusicDisplayMode, StringComparison.Ordinal))
        {
            settings.MusicDisplayMode = normalizedMusicDisplayMode;
            changed = true;
        }

        string normalizedMusicSpectrumStyle = NormalizeMusicSpectrumStyle(settings.MusicSpectrumStyle);
        if (!string.Equals(settings.MusicSpectrumStyle, normalizedMusicSpectrumStyle, StringComparison.Ordinal))
        {
            settings.MusicSpectrumStyle = normalizedMusicSpectrumStyle;
            changed = true;
        }

        changed |= settings.Music.NormalizePlaybackPreferences();

        double normalizedWidgetWidth = double.IsFinite(settings.DefaultWidgetWidth)
            ? Math.Clamp(settings.DefaultWidgetWidth, MinWidgetWidth, 1200)
            : DefaultWidgetWidth;
        if (Math.Abs(settings.DefaultWidgetWidth - normalizedWidgetWidth) > 0.0001)
        {
            settings.DefaultWidgetWidth = normalizedWidgetWidth;
            changed = true;
        }

        double normalizedWidgetHeight = double.IsFinite(settings.DefaultWidgetHeight)
            ? Math.Clamp(settings.DefaultWidgetHeight, MinWidgetHeight, 1200)
            : DefaultWidgetHeight;
        if (Math.Abs(settings.DefaultWidgetHeight - normalizedWidgetHeight) > 0.0001)
        {
            settings.DefaultWidgetHeight = normalizedWidgetHeight;
            changed = true;
        }

        return changed;
    }

    private static double NormalizeScale(double value, double defaultValue, double min, double max)
    {
        return double.IsFinite(value)
            ? Math.Clamp(value, min, max)
            : defaultValue;
    }

    public static double NormalizeIconSize(double value) =>
        NormalizeScale(value, DefaultIconSize, MinIconSize, MaxIconSize);

    public static double NormalizeTextSize(double value) =>
        NormalizeScale(value, DefaultTextSize, MinTextSize, MaxTextSize);

    private static bool NormalizeOptionalTextSize(double value, Action<double> assign)
    {
        if (value <= 0 || !double.IsFinite(value))
        {
            return false;
        }

        double normalized = NormalizeTextSize(value);
        if (Math.Abs(value - normalized) <= 0.0001)
        {
            return false;
        }

        assign(normalized);
        return true;
    }

    public static string NormalizeMusicDisplayMode(string? mode)
    {
        return mode switch
        {
            MusicDisplayModeCover => MusicDisplayModeCover,
            MusicDisplayModeControls => MusicDisplayModeControls,
            MusicDisplayModeRecordVertical => MusicDisplayModeRecordVertical,
            MusicDisplayModeRecordHorizontal => MusicDisplayModeRecordHorizontal,
            _ => MusicDisplayModeAuto
        };
    }

    public static string NormalizeMusicSpectrumStyle(string? style) =>
        style is MusicSpectrumStyleAuto or MusicSpectrumStyleOff or
            MusicSpectrumStyleSymmetricWave or MusicSpectrumStyleWaveformScrub or
            MusicSpectrumStylePeakHoldBars or MusicSpectrumStyleAuroraSilk or
            MusicSpectrumStyleMatrixLed or MusicSpectrumStyleVinylRadialHalo
            ? style
            : MusicSettingsSlice.DefaultSpectrumStyle;

    public static bool TryGetLayoutDensityPresetValues(
        string? preset,
        out LayoutDensityPresetValues values) =>
        Contracts.LayoutDensityKinds.TryGetPresetValues(preset, out values);

    public static void ApplyLayoutDensityPreset(AppSettings settings, string preset)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (!TryGetLayoutDensityPresetValues(preset, out LayoutDensityPresetValues values))
        {
            return;
        }

        if (Contracts.LayoutDensityKinds.IsDesktop(preset))
        {
            settings.FileWidget.FileIconProfile = Contracts.FileIconProfile.FromPreset(preset);
            return;
        }
        settings.IconSize = values.IconSize;
        settings.TextSize = values.TextSize;
        settings.LayoutDensityScale = values.DensityScale;
        settings.HorizontalSpacingScale = values.HorizontalSpacingScale;
        settings.VerticalSpacingScale = values.VerticalSpacingScale;
        settings.FileNameWidthScale = values.FileNameWidthScale;
        settings.LayoutDensity = preset;
    }

    public static string ResolveLayoutDensityPreset(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return Contracts.LayoutDensityKinds.ResolvePreset(
            settings.IconSize,
            settings.TextSize,
            settings.LayoutDensityScale,
            settings.HorizontalSpacingScale,
            settings.VerticalSpacingScale,
            settings.FileNameWidthScale,
            settings.FileNameLineCount);
    }

    private static bool NearlyEqual(double left, double right) =>
        Math.Abs(left - right) <= 0.0001;

    public static int NormalizeFileNameLineCount(int value) =>
        Contracts.LayoutDensityKinds.NormalizeFileNameLineCount(value);

    public static string NormalizeWidgetChromeModeSetting(string? value, WidgetChromeMode fallback)
    {
        return WidgetChromeModeNames.NormalizeSettingValue(value, fallback);
    }

    public static string NormalizeWidgetCollapseBehavior(string? value)
    {
        return WidgetCollapseBehaviorNames.ToSettingValue(
            WidgetCollapseBehaviorNames.Normalize(value));
    }

    public static string NormalizeWidgetAnimationEffect(string? effect) =>
        Contracts.WidgetAnimationKinds.NormalizeEffect(effect);

    public static string NormalizeWidgetAnimationSpeed(string? speed) =>
        Contracts.WidgetAnimationKinds.NormalizeSpeed(speed);

    public static string NormalizeWidgetAnimationSlideDirection(string? direction) =>
        Contracts.WidgetAnimationKinds.NormalizeSlideDirection(direction);

    public static string NormalizeWidgetAnimationEasingIntensity(string? intensity) =>
        Contracts.WidgetAnimationKinds.NormalizeEasingIntensity(intensity);

    public static string NormalizeWidgetCompactWidthMode(string? value) =>
        CapsuleOptionKinds.NormalizeWidthMode(value);

    public static string NormalizeWidgetCompactExpansionDirection(string? value) =>
        CapsuleOptionKinds.NormalizeExpansionDirection(value);

    public static string NormalizeWidgetCapsuleArrangementMode(string? value) =>
        CapsuleOptionKinds.NormalizeArrangementMode(value);

    public static string NormalizeWidgetCapsuleBarPlacement(string? value) =>
        CapsuleOptionKinds.NormalizeBarPlacement(value);

    public static string NormalizeWidgetCapsuleBarDirection(string? value) =>
        CapsuleOptionKinds.NormalizeBarDirection(value);

    public static double NormalizeWidgetCapsuleBarSpacing(double value) =>
        CapsuleOptionKinds.NormalizeBarSpacing(value);

    public static double NormalizeWidgetSnapSpacing(double value)
    {
        double finiteValue = double.IsFinite(value)
            ? value
            : DefaultWidgetSnapSpacing;
        return Math.Clamp(finiteValue, MinWidgetSnapSpacing, MaxWidgetSnapSpacing);
    }

    public static string NormalizeWidgetCollapsedStyle(string? value)
    {
        if (string.Equals(value, WidgetCollapsedStylePill, StringComparison.OrdinalIgnoreCase))
        {
            return WidgetCollapsedStylePill;
        }

        if (string.Equals(value, WidgetCollapsedStyleSmart, StringComparison.OrdinalIgnoreCase))
        {
            return WidgetCollapsedStyleSmart;
        }

        return string.Equals(value, WidgetCollapsedStyleMinimal, StringComparison.OrdinalIgnoreCase)
            ? WidgetCollapsedStyleMinimal
            : WidgetCollapsedStyleSummary;
    }

    public static string NormalizeWidgetCompactContentMode(string? value) =>
        CapsuleOptionKinds.NormalizeContentMode(value);

    public static string NormalizeWidgetCompactAnimationEffect(string? value) =>
        CapsuleOptionKinds.NormalizeAnimationEffect(value);

    public static int NormalizeWidgetCompactAnimationDurationMs(int value) =>
        CapsuleOptionKinds.NormalizeAnimationDurationMs(value);

    public static int NormalizeWidgetCompactExpandDelayMs(int value) =>
        CapsuleOptionKinds.NormalizeExpandDelayMs(value);

    public static int NormalizeWidgetCompactCollapseDelayMs(int value) =>
        CapsuleOptionKinds.NormalizeCollapseDelayMs(value);

    public static string NormalizeWidgetCompactHoverResponse(string? value) =>
        CapsuleOptionKinds.NormalizeHoverResponse(value);

    public static string ResolveWidgetCompactHoverResponse(int expandDelayMs, int collapseDelayMs) =>
        CapsuleOptionKinds.ResolveHoverResponse(expandDelayMs, collapseDelayMs);

    public static string NormalizeWidgetCompactMediaCornerMode(string? value)
    {
        if (string.Equals(value, WidgetCompactMediaCornerSquare, StringComparison.OrdinalIgnoreCase))
        {
            return WidgetCompactMediaCornerSquare;
        }

        if (string.Equals(value, WidgetCompactMediaCornerSmall, StringComparison.OrdinalIgnoreCase))
        {
            return WidgetCompactMediaCornerSmall;
        }

        return string.Equals(value, WidgetCompactMediaCornerRound, StringComparison.OrdinalIgnoreCase)
            ? WidgetCompactMediaCornerRound
            : WidgetCompactMediaCornerFollowWidget;
    }

    // Uplifted from the settings shell's capsule section (batch 33) so the
    // CapsuleSettingsCoordinator and the shell's binding state share one
    // preset mapping, like the animation-normalizer precedent of batch 29.
    public static int? WidgetCompactAnimationPresetDurationMs(string? effect) =>
        CapsuleOptionKinds.AnimationPresetDurationMs(effect);

    public static (int Expand, int Collapse)? WidgetCompactHoverResponsePresetDelays(string? response) =>
        CapsuleOptionKinds.HoverResponsePresetDelays(response);

    public static string NormalizeWidgetTitleIconModeSetting(string? value)
    {
        return WidgetTitleIconModeNames.NormalizeSettingValue(value);
    }

    public static string NormalizeWidgetHoverButtonActions(string? value)
    {
        var normalized = ParseWidgetHoverButtonActions(value);
        return normalized.Count == 0
            ? DefaultWidgetHoverButtonActions
            : string.Join(",", normalized);
    }

    public static bool CanToggleWidgetHoverButtonAction(string? value, string action)
    {
        var selected = ParseWidgetHoverButtonActions(value);
        return selected.Contains(action, StringComparer.Ordinal)
            ? selected.Count > 1
            : selected.Count < 3 && SupportedWidgetHoverButtonActions.Contains(action, StringComparer.Ordinal);
    }

    public static bool TryUpdateWidgetHoverButtonAction(
        string? value,
        string action,
        bool isSelected,
        out string updatedValue)
    {
        var selected = ParseWidgetHoverButtonActions(value).ToHashSet(StringComparer.Ordinal);
        if (!SupportedWidgetHoverButtonActions.Contains(action, StringComparer.Ordinal) ||
            (isSelected && !selected.Contains(action) && selected.Count >= 3) ||
            (!isSelected && selected.Contains(action) && selected.Count <= 1))
        {
            updatedValue = string.Join(",", SupportedWidgetHoverButtonActions.Where(selected.Contains));
            return false;
        }

        if (isSelected)
        {
            selected.Add(action);
        }
        else
        {
            selected.Remove(action);
        }

        updatedValue = string.Join(",", SupportedWidgetHoverButtonActions.Where(selected.Contains));
        return true;
    }

    public static IReadOnlyList<string> ParseWidgetHoverButtonActions(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [WidgetHoverActionAdd, WidgetHoverActionMore];
        }

        var selected = new List<string>();
        foreach (string rawPart in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            string? normalized = SupportedWidgetHoverButtonActions.FirstOrDefault(action =>
                string.Equals(action, rawPart, StringComparison.OrdinalIgnoreCase));
            if (normalized is null || selected.Contains(normalized))
            {
                continue;
            }

            selected.Add(normalized);
            if (selected.Count == 3)
            {
                break;
            }
        }

        return selected.Count == 0
            ? [WidgetHoverActionAdd, WidgetHoverActionMore]
            : selected;
    }

    public static string NormalizeWidgetLayerModeSetting(string? value)
    {
        return value switch
        {
            WidgetLayerModeDesktopPinned => WidgetLayerModeDesktopPinned,
            WidgetLayerModeQuickReveal => WidgetLayerModeQuickReveal,
            _ => WidgetLayerModeDynamic
        };
    }

    public static string NormalizeDynamicClickRaiseScopeSetting(string? value)
    {
        return value switch
        {
            DynamicClickRaiseScopeSingle => DynamicClickRaiseScopeSingle,
            DynamicClickRaiseScopeAllDisplays or DynamicClickRaiseScopeGroup => DynamicClickRaiseScopeAllDisplays,
            _ => DynamicClickRaiseScopeCurrentDisplay
        };
    }

    private static bool NormalizeAppearanceSettings(AppSettings settings)
    {
        bool changed = false;

        if (settings.Theme is not ("System" or "Light" or "Dark"))
        {
            settings.Theme = "System";
            changed = true;
        }

        if (settings.Language is not (LanguageSystem or LanguageChinese or LanguageChineseTraditional or LanguageEnglish or LanguageJapanese or LanguageGerman or LanguagePortuguese
            or LanguageHindi or LanguageSpanish or LanguageFrench or LanguageArabic or LanguageBengali or LanguageRussian or LanguageKorean or LanguageTurkish))
        {
            settings.Language = LanguageSystem;
            changed = true;
        }

        if (settings.AccentColorMode is not ("System" or "Custom"))
        {
            settings.AccentColorMode = "System";
            changed = true;
        }

        if (!AccentColorHelper.TryParseHex(settings.CustomAccentColor, out _))
        {
            settings.CustomAccentColor = AccentColorHelper.DefaultAccentColorHex;
            changed = true;
        }

        return changed;
    }

    private static bool NormalizeWidgetContentSettings(AppSettings settings)
    {
        bool changed = false;

        string normalizedFolderOpenBehavior =
            FileWidgetFolderOpenBehaviorNames.NormalizeGlobal(
                settings.FileWidgetFolderOpenBehavior);
        if (!string.Equals(
                settings.FileWidgetFolderOpenBehavior,
                normalizedFolderOpenBehavior,
                StringComparison.Ordinal))
        {
            settings.FileWidgetFolderOpenBehavior = normalizedFolderOpenBehavior;
            changed = true;
        }

        changed |= RetireLegacyWidgets(settings);
        changed |= WidgetGroupSettings.Normalize(settings);
        if (!settings.WidgetGroupsEnabled)
        {
            // Grouping is a normal widget operation rather than an optional
            // runtime capability. Keep the old flag readable, but migrate all
            // settings files to the always-available behavior.
            settings.WidgetGroupsEnabled = true;
            changed = true;
        }

        foreach (var widget in settings.Widgets)
        {
            if (!WidgetRegistry.Default.IsKnown(widget.WidgetKind) &&
                !WidgetKindJsonConverter.IsUnknownFutureKind(widget.WidgetKind))
            {
                widget.WidgetKind = WidgetKind.File;
                changed = true;
            }

            widget.Metadata ??= [];
            changed |= PruneWidgetFileAddedAtEntries(widget);

            changed |= WidgetTitleStyle.Normalize(widget);
            if (widget.IconSizeOverride is { } iconSizeOverride)
            {
                double normalizedIconSize = NormalizeIconSize(iconSizeOverride);
                if (Math.Abs(iconSizeOverride - normalizedIconSize) > 0.0001)
                {
                    widget.IconSizeOverride = normalizedIconSize;
                    changed = true;
                }
            }

            if (widget.CompactWidth is { } compactWidth)
            {
                double? normalizedCompactWidth = double.IsFinite(compactWidth)
                    ? WidgetCompactBoundsCalculator.ClampLogicalWidth(compactWidth)
                    : null;
                if (normalizedCompactWidth != compactWidth &&
                    (!normalizedCompactWidth.HasValue || Math.Abs(compactWidth - normalizedCompactWidth.Value) > 0.0001))
                {
                    widget.CompactWidth = normalizedCompactWidth;
                    changed = true;
                }
            }

            if (widget.Metadata.TryGetValue(WidgetChromeModeNames.MetadataKey, out string? chromeModeValue))
            {
                var normalizedChromeMode = WidgetChromeModeNames.NormalizeMode(
                    chromeModeValue,
                    WidgetChromeMode.System,
                    allowSystem: true);
                if (normalizedChromeMode == WidgetChromeMode.System)
                {
                    widget.Metadata.Remove(WidgetChromeModeNames.MetadataKey);
                    changed = true;
                }
                else
                {
                    string normalizedChromeModeValue = WidgetChromeModeNames.ToSettingValue(normalizedChromeMode);
                    if (!string.Equals(chromeModeValue, normalizedChromeModeValue, StringComparison.Ordinal))
                    {
                        widget.Metadata[WidgetChromeModeNames.MetadataKey] = normalizedChromeModeValue;
                        changed = true;
                    }
                }
            }

            if (widget.Metadata.TryGetValue(WidgetCollapseBehaviorNames.MetadataKey, out string? collapseBehaviorValue))
            {
                WidgetCollapseBehavior normalizedBehavior = WidgetCollapseBehaviorNames.Normalize(
                    collapseBehaviorValue,
                    WidgetCollapseBehavior.System,
                    allowSystem: true);
                if (normalizedBehavior == WidgetCollapseBehavior.System)
                {
                    widget.Metadata.Remove(WidgetCollapseBehaviorNames.MetadataKey);
                    changed = true;
                }
                else
                {
                    string normalizedValue = WidgetCollapseBehaviorNames.ToSettingValue(normalizedBehavior);
                    if (!string.Equals(collapseBehaviorValue, normalizedValue, StringComparison.Ordinal))
                    {
                        widget.Metadata[WidgetCollapseBehaviorNames.MetadataKey] = normalizedValue;
                        changed = true;
                    }
                }
            }

            if (widget.Metadata.TryGetValue(WidgetCompactExpansionDirectionPolicy.OverrideMetadataKey, out string? expansionDirectionValue))
            {
                string? normalizedDirection = WidgetCompactExpansionDirectionPolicy.NormalizeOverride(expansionDirectionValue);
                if (normalizedDirection is null)
                {
                    widget.Metadata.Remove(WidgetCompactExpansionDirectionPolicy.OverrideMetadataKey);
                    changed = true;
                }
                else if (!string.Equals(expansionDirectionValue, normalizedDirection, StringComparison.Ordinal))
                {
                    widget.Metadata[WidgetCompactExpansionDirectionPolicy.OverrideMetadataKey] = normalizedDirection;
                    changed = true;
                }
            }

            if (WidgetFileStackSettings.NormalizeOverrides(widget))
            {
                changed = true;
            }

            if (FileWidgetFolderOpenBehaviorNames.NormalizeOverride(widget))
            {
                changed = true;
            }

            if (WidgetForegroundSettings.NormalizeOverrides(widget))
            {
                changed = true;
            }

            if (WidgetTitleIconCustomization.NormalizeOverrides(widget))
            {
                changed = true;
            }

            if (WidgetBackgroundCustomization.NormalizeOverrides(widget))
            {
                changed = true;
            }

            if (WidgetBorderCustomization.NormalizeOverrides(widget))
            {
                changed = true;
            }

            if (widget.IsDisabled &&
                widget.WidgetKind is not (WidgetKind.Glance or WidgetKind.Custom) &&
                !WidgetKindJsonConverter.IsUnknownFutureKind(widget.WidgetKind))
            {
                widget.IsDisabled = false;
                changed = true;
            }
        }

        return changed;
    }

    private static bool RetireLegacyWidgets(AppSettings settings) =>
        RetireWidgetKind(settings, WidgetKind.Productivity);

    internal static bool RetireWidgetKind(AppSettings settings, WidgetKind kindToRetire)
    {
        settings.Widgets ??= [];
        bool hasRetiredWidget = settings.Widgets.Any(
            widget => widget.WidgetKind == kindToRetire);
        if (!hasRetiredWidget)
        {
            return false;
        }

        HashSet<string> retiredIds = settings.Widgets
            .Where(widget => widget.WidgetKind == kindToRetire)
            .Select(widget => widget.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .ToHashSet(StringComparer.Ordinal);

        settings.WidgetGroups ??= [];
        settings.DeletedWidgetIds ??= [];
        HashSet<string> deletedIds = settings.DeletedWidgetIds.ToHashSet(StringComparer.Ordinal);

        foreach (WidgetGroupConfig? group in settings.WidgetGroups)
        {
            if (group?.MemberIds is not { Count: > 0 } ||
                !group.MemberIds.Any(retiredIds.Contains))
            {
                continue;
            }

            bool activeWasRetired = retiredIds.Contains(group.ActiveMemberId);
            List<string> remainingMembers = group.MemberIds
                .Where(id => !retiredIds.Contains(id) &&
                             !deletedIds.Contains(id) &&
                             settings.Widgets.Any(w => string.Equals(w.Id, id, StringComparison.Ordinal)))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (activeWasRetired && remainingMembers.Count > 0)
            {
                TransferCapsuleIdentityOnRetire(settings, group.ActiveMemberId, remainingMembers[0]);
                group.ActiveMemberId = remainingMembers[0];
            }

            group.MemberIds.RemoveAll(retiredIds.Contains);

            if (remainingMembers.Count == 1)
            {
                WidgetConfig? survivor = settings.Widgets.FirstOrDefault(
                    w => string.Equals(w.Id, remainingMembers[0], StringComparison.Ordinal));
                if (survivor is not null)
                {
                    ApplyDissolvedGroupLayoutToMember(group, survivor);
                    WidgetGroupCompactStatePolicy.ClearStaleCompactPlacementOnUngroup(group, survivor, settings.WidgetShell.WidgetCollapseBehavior);
                    MigrateDissolvedGroupTopologySurface(settings, group.SurfaceId, survivor.Id);
                }
            }
        }

        if (settings.WidgetCapsuleBarOrder is not null && retiredIds.Count > 0)
        {
            settings.WidgetCapsuleBarOrder.RemoveAll(retiredIds.Contains);
        }

        if (settings.WidgetCapsuleFreePlacements is not null)
        {
            foreach (string retiredId in retiredIds)
            {
                settings.WidgetCapsuleFreePlacements.Remove(retiredId);
            }
        }

        if (settings.WidgetTopologyLayouts is not null && retiredIds.Count > 0)
        {
            foreach (WidgetTopologyLayoutProfile? profile in settings.WidgetTopologyLayouts.Values)
            {
                if (profile?.Surfaces is null)
                {
                    continue;
                }

                foreach (string retiredId in retiredIds)
                {
                    profile.Surfaces.Remove(retiredId);
                }
            }
        }

        settings.Widgets.RemoveAll(
            widget => widget.WidgetKind == kindToRetire);
        return true;
    }

    private static void TransferCapsuleIdentityOnRetire(
        AppSettings settings,
        string previousWidgetId,
        string targetWidgetId)
    {
        if (string.IsNullOrWhiteSpace(previousWidgetId) ||
            string.IsNullOrWhiteSpace(targetWidgetId) ||
            string.Equals(previousWidgetId, targetWidgetId, StringComparison.Ordinal))
        {
            return;
        }

        if (settings.WidgetCapsuleBarOrder is not null)
        {
            int previousIndex = settings.WidgetCapsuleBarOrder.FindIndex(id =>
                string.Equals(id, previousWidgetId, StringComparison.Ordinal));
            settings.WidgetCapsuleBarOrder.RemoveAll(id =>
                string.Equals(id, targetWidgetId, StringComparison.Ordinal));
            if (previousIndex >= 0 && settings.WidgetCapsuleBarOrder.Count > 0)
            {
                previousIndex = Math.Clamp(previousIndex, 0, settings.WidgetCapsuleBarOrder.Count - 1);
                settings.WidgetCapsuleBarOrder[previousIndex] = targetWidgetId;
            }
        }

        if (settings.WidgetCapsuleFreePlacements is not null &&
            settings.WidgetCapsuleFreePlacements.Remove(previousWidgetId, out WidgetCompactPlacement? placement) &&
            placement is not null)
        {
            settings.WidgetCapsuleFreePlacements[targetWidgetId] = CloneCompactPlacementForRetire(placement)!;
        }
    }

    private static void ApplyDissolvedGroupLayoutToMember(WidgetGroupConfig group, WidgetConfig member)
    {
        member.X = group.X;
        member.Y = group.Y;
        member.PositionAnchor = group.PositionAnchor;
        member.PositionMarginX = group.PositionMarginX;
        member.PositionMarginY = group.PositionMarginY;
        member.LastUserPlacementUtc = group.LastUserPlacementUtc;
        member.LastUserPlacementTopologyKey = group.LastUserPlacementTopologyKey;
        member.PositionMonitorKey = group.PositionMonitorKey;
        member.PositionMonitorDeviceName = group.PositionMonitorDeviceName;
        member.PositionMonitorStableId = group.PositionMonitorStableId;
        member.PositionMonitorWasPrimary = group.PositionMonitorWasPrimary;
        member.ScreenBindingMode = group.ScreenBindingMode;
        member.BoundScreenId = group.BoundScreenId;
        member.BoundScreenLabel = group.BoundScreenLabel;
        member.DisconnectCollapsedForScreenId = group.DisconnectCollapsedForScreenId;
        member.BoundsCoordinateVersion = group.BoundsCoordinateVersion;
        member.Width = group.Width;
        member.Height = group.Height;
        member.IsPositionLocked = group.IsPositionLocked;
        member.IsSizeLocked = group.IsSizeLocked;
        member.IsCollapsed = group.IsCollapsed;
        member.CompactPlacement = CloneCompactPlacementForRetire(group.CompactPlacement);
        member.CompactWidth = group.CompactWidth;
        member.IsVisible = group.IsVisible;

        WidgetCollapseBehaviorNames.SetOverride(
            member,
            WidgetCollapseBehaviorNames.Normalize(
                group.CollapseBehavior,
                WidgetCollapseBehavior.System,
                allowSystem: true));
    }

    private static WidgetCompactPlacement? CloneCompactPlacementForRetire(WidgetCompactPlacement? source)
    {
        return source is null
            ? null
            : new WidgetCompactPlacement
            {
                X = source.X,
                Y = source.Y,
                PositionAnchor = source.PositionAnchor,
                PositionMarginX = source.PositionMarginX,
                PositionMarginY = source.PositionMarginY,
                PositionMonitorKey = source.PositionMonitorKey,
                PositionMonitorDeviceName = source.PositionMonitorDeviceName,
                PositionMonitorStableId = source.PositionMonitorStableId,
                PositionMonitorWasPrimary = source.PositionMonitorWasPrimary,
                BoundsCoordinateVersion = source.BoundsCoordinateVersion
            };
    }

    private static void MigrateDissolvedGroupTopologySurface(
        AppSettings settings,
        string? groupSurfaceId,
        string survivorWidgetId)
    {
        if (string.IsNullOrWhiteSpace(groupSurfaceId) ||
            string.IsNullOrWhiteSpace(survivorWidgetId) ||
            settings.WidgetTopologyLayouts is null)
        {
            return;
        }

        foreach (WidgetTopologyLayoutProfile? profile in settings.WidgetTopologyLayouts.Values)
        {
            if (profile?.Surfaces is not null &&
                profile.Surfaces.Remove(groupSurfaceId, out WidgetSurfaceLayoutProfile? surface) &&
                surface is not null)
            {
                profile.Surfaces[survivorWidgetId] = surface;
            }
        }
    }

    internal static bool NormalizeFeatureWidgetSettings(AppSettings settings)
    {
        return FeatureWidgetSettings.Normalize(settings);
    }

    public static string GetDefaultManagedStorageRootPath()
    {
        return ManagedStoragePathService.IsolatedStorageDefault() ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "DeskBox");
    }

    public static string GetRecommendedManagedStorageRootPath()
    {
        return ManagedStoragePathService.GetRecommendedPath();
    }

    public static string NormalizeManagedStorageRootPath(string? path)
    {
        string candidate = string.IsNullOrWhiteSpace(path)
            ? GetDefaultManagedStorageRootPath()
            : Environment.ExpandEnvironmentVariables(path.Trim());

        try
        {
            return Path.GetFullPath(candidate);
        }
        catch
        {
            return GetDefaultManagedStorageRootPath();
        }
    }

    public static string GetDefaultCustomWidgetExportRootPath() =>
        CustomWidgetLocalFileEngine.GetDefaultExportRootPath();

    public static string NormalizeCustomWidgetExportRootPath(string? path) =>
        CustomWidgetLocalFileEngine.ResolveEffectiveExportRootPath(path);

    private static bool NormalizeOrganizerSettings(AppSettings settings)
    {
        bool changed = false;

        string normalizedAttachmentStorageMode = NormalizeAttachmentStorageMode(settings.AttachmentStorageMode);
        if (!string.Equals(settings.AttachmentStorageMode, normalizedAttachmentStorageMode, StringComparison.Ordinal))
        {
            settings.AttachmentStorageMode = normalizedAttachmentStorageMode;
            changed = true;
        }

        string normalizedFileStackGroupBy = NormalizeFileStackGroupBy(settings.FileStackGroupBy);
        if (normalizedFileStackGroupBy == FileStackGroupByDateAdded)
        {
            normalizedFileStackGroupBy = FileStackGroupByKind;
        }
        if (!string.Equals(settings.FileStackGroupBy, normalizedFileStackGroupBy, StringComparison.Ordinal))
        {
            settings.FileStackGroupBy = normalizedFileStackGroupBy;
            changed = true;
        }

        int normalizedFileStackThreshold = NormalizeFileStackThreshold(settings.FileStackThreshold);
        if (settings.FileStackThreshold != normalizedFileStackThreshold)
        {
            settings.FileStackThreshold = normalizedFileStackThreshold;
            changed = true;
        }

        string normalizedFileStackOrderBy = NormalizeFileStackOrderBy(settings.FileStackOrderBy);
        if (!string.Equals(settings.FileStackOrderBy, normalizedFileStackOrderBy, StringComparison.Ordinal))
        {
            settings.FileStackOrderBy = normalizedFileStackOrderBy;
            changed = true;
        }

        string normalizedFileStackOpenMode = NormalizeFileStackOpenMode(
            settings.FileStackOpenMode);
        if (!string.Equals(
                settings.FileStackOpenMode,
                normalizedFileStackOpenMode,
                StringComparison.Ordinal))
        {
            settings.FileStackOpenMode = normalizedFileStackOpenMode;
            changed = true;
        }

        string normalizedPopoverLayout = NormalizeFileStackPopoverLayout(
            settings.FileStackPopoverLayout);
        if (!string.Equals(
                settings.FileStackPopoverLayout,
                normalizedPopoverLayout,
                StringComparison.Ordinal))
        {
            settings.FileStackPopoverLayout = normalizedPopoverLayout;
            changed = true;
        }

        string normalizedPopoverStyle = NormalizeFileStackPopoverStyle(
            settings.FileStackPopoverStyle);
        if (!string.Equals(
                settings.FileStackPopoverStyle,
                normalizedPopoverStyle,
                StringComparison.Ordinal))
        {
            settings.FileStackPopoverStyle = normalizedPopoverStyle;
            changed = true;
        }

        string normalizedUnmatchedBehavior = NormalizeFileStackUnmatchedBehavior(
            settings.FileStackUnmatchedBehavior);
        if (!string.Equals(
                settings.FileStackUnmatchedBehavior,
                normalizedUnmatchedBehavior,
                StringComparison.Ordinal))
        {
            settings.FileStackUnmatchedBehavior = normalizedUnmatchedBehavior;
            changed = true;
        }

        settings.FileStackCustomRules ??= [];
        var normalizedRules = new List<FileStackCustomRule>();
        var usedRuleIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in settings.FileStackCustomRules
                     .Where(rule => rule is not null)
                     .Take(MaxFileStackCustomRules))
        {
            string id = rule.Id?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(id) || !usedRuleIds.Add(id))
            {
                do
                {
                    id = Guid.NewGuid().ToString("N");
                }
                while (!usedRuleIds.Add(id));
            }

            string name = (rule.Name ?? string.Empty).Trim();
            if (name.Length > 80)
            {
                name = name[..80];
            }

            var extensions = NormalizeFileStackExtensions(rule.Extensions)
                .Take(MaxFileStackExtensionsPerRule)
                .ToList();
            normalizedRules.Add(new FileStackCustomRule
            {
                Id = id,
                Name = name,
                Extensions = extensions
            });
        }

        if (!FileStackCustomRulesEqual(settings.FileStackCustomRules, normalizedRules))
        {
            settings.FileStackCustomRules = normalizedRules;
            changed = true;
        }

        if (!Contracts.ManagedDropActions.IsValid(settings.ManagedDropAction))
        {
            settings.ManagedDropAction = ManagedDropActionMove;
            changed = true;
        }

        if (!Contracts.ManagedDropActions.IsValid(settings.ManagedDragOutAction))
        {
            settings.ManagedDragOutAction = ManagedDropActionMove;
            changed = true;
        }

        string normalizedRootPath = NormalizeManagedStorageRootPath(settings.DefaultManagedStorageRootPath);
        if (!string.Equals(settings.DefaultManagedStorageRootPath, normalizedRootPath, StringComparison.OrdinalIgnoreCase))
        {
            settings.DefaultManagedStorageRootPath = normalizedRootPath;
            changed = true;
        }

        // Null-guard only for the migration seed read in LoadAsync: the live
        // list, sorting, and field defaults moved to
        // DesktopOrganizationHistoryStore (local-layer domain). The entry cap
        // stays with OrganizationHistoryPolicy as before.
        settings.RecentOrganizationHistory ??= [];

        settings.DesktopOrganizationRules ??= [];
        // Deletion is decided by the widget tombstone (DeletedWidgetIds, or a
        // target id that no longer resolves to any widget), never by probing
        // the disk: a detached drive is indistinguishable from a deleted
        // folder at load time, and widget hydration recreates mapped folders
        // anyway. Recoverable target states - the widget is disabled, or the
        // mapped path has not been backfilled yet - leave the rule enabled
        // and merely pending, so a later re-enable or backfill resumes
        // organization instead of losing the rule permanently.
        var liveWidgetIds = settings.Widgets
            .Where(widget => !settings.DeletedWidgetIds.Contains(widget.Id))
            .Select(widget => widget.Id)
            .ToHashSet(StringComparer.Ordinal);
        bool deletedTargetDisabled = false;
        var normalizedDesktopRules = settings.DesktopOrganizationRules
            .Where(rule => rule is not null)
            .Select(rule =>
            {
                rule.Id = string.IsNullOrWhiteSpace(rule.Id)
                    ? Guid.NewGuid().ToString("N")
                    : rule.Id.Trim();
                rule.TargetWidgetId = rule.TargetWidgetId?.Trim() ?? string.Empty;
                rule.CategoryIds = NormalizeDesktopOrganizationValues(
                    rule.CategoryIds,
                    StringComparer.Ordinal);
                rule.SubtypeIds = NormalizeDesktopOrganizationValues(
                    rule.SubtypeIds,
                    StringComparer.Ordinal);
                rule.Extensions = NormalizeDesktopOrganizationExtensions(rule.Extensions);
                rule.ExcludedExtensions = NormalizeDesktopOrganizationExtensions(rule.ExcludedExtensions);
                if (rule.IsEnabled && !liveWidgetIds.Contains(rule.TargetWidgetId))
                {
                    rule.IsEnabled = false;
                    deletedTargetDisabled = true;
                }
                return rule;
            })
            .Where(rule => !string.IsNullOrWhiteSpace(rule.TargetWidgetId))
            .GroupBy(rule => rule.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToList();
        if (normalizedDesktopRules.Count != settings.DesktopOrganizationRules.Count)
        {
            changed = true;
        }
        settings.DesktopOrganizationRules = normalizedDesktopRules;
        // Effective means an enabled rule targeting a live widget with at
        // least one matcher. The organizer normalize runs after the
        // widget-layout merge, so "live" reflects the real widget list; a
        // target that exists but is not yet usable keeps the switch on (the
        // runtime resolver skips such rules until the target recovers).
        bool hasEffectiveDesktopOrganizationRule = normalizedDesktopRules.Any(rule =>
            rule.IsEnabled &&
            liveWidgetIds.Contains(rule.TargetWidgetId) &&
            (rule.CategoryIds.Count > 0 ||
             rule.SubtypeIds.Count > 0 ||
             rule.Extensions.Count > 0));
        if (settings.DesktopAutoOrganizationEnabled &&
            !hasEffectiveDesktopOrganizationRule &&
            deletedTargetDisabled)
        {
            // Only a truly deleted target may close the master switch
            // automatically; recoverable unavailability keeps the switch on
            // and is surfaced through a notification instead. The baseline is
            // preserved on purpose: the watcher reconciles with
            // BaselineUtc ?? now, and clearing it here would widen the
            // post-restart organization window.
            settings.DesktopAutoOrganizationEnabled = false;
            changed = true;
            App.Log(
                "[DesktopAutoOrganization] Master switch closed automatically: " +
                "the last effective rule target widget was deleted.");
        }
        int normalizedAutoOrganizationDelay = DesktopAutoOrganizationPolicy.NormalizeDelaySeconds(
            settings.DesktopOrganization.DesktopAutoOrganizationDelaySeconds);
        if (settings.DesktopOrganization.DesktopAutoOrganizationDelaySeconds != normalizedAutoOrganizationDelay)
        {
            settings.DesktopOrganization.DesktopAutoOrganizationDelaySeconds = normalizedAutoOrganizationDelay;
            changed = true;
        }

        foreach (var widget in settings.Widgets)
        {
            if (!widget.FollowsDefaultStoragePath)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(widget.ManagedFolderName) && !string.IsNullOrWhiteSpace(widget.MappedFolderPath))
            {
                widget.ManagedFolderName = Path.GetFileName(widget.MappedFolderPath.TrimEnd(
                    Path.DirectorySeparatorChar,
                    Path.AltDirectorySeparatorChar));
                changed = true;
            }

            if (!string.IsNullOrWhiteSpace(widget.ManagedFolderName))
            {
                string normalizedWidgetPath = string.IsNullOrWhiteSpace(widget.MappedFolderPath)
                    ? Path.Combine(normalizedRootPath, widget.ManagedFolderName)
                    : NormalizeManagedStorageRootPath(widget.MappedFolderPath);
                if (!string.Equals(widget.MappedFolderPath, normalizedWidgetPath, StringComparison.OrdinalIgnoreCase))
                {
                    string? previousMappedPath = widget.MappedFolderPath;
                    if (!string.IsNullOrWhiteSpace(previousMappedPath))
                    {
                        WidgetPathRebaseHelper.RebaseFolderTree(
                            widget,
                            previousMappedPath,
                            normalizedWidgetPath);
                    }
                    widget.MappedFolderPath = normalizedWidgetPath;
                    changed = true;
                }
            }
        }

        return changed;
    }

    private static List<string> NormalizeDesktopOrganizationValues(
        IEnumerable<string>? values,
        StringComparer comparer)
    {
        return (values ?? [])
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(comparer)
            .ToList();
    }

    private static List<string> NormalizeDesktopOrganizationExtensions(
        IEnumerable<string>? extensions)
    {
        return (extensions ?? [])
            .Select(DesktopOrganizationClassifier.NormalizeExtension)
            .Where(extension => !string.IsNullOrWhiteSpace(extension))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static string NormalizeAttachmentStorageMode(string? storageMode)
    {
        return string.Equals(storageMode, AttachmentStorageModeCopy, StringComparison.OrdinalIgnoreCase)
            ? AttachmentStorageModeCopy
            : AttachmentStorageModeLink;
    }

    // Canonical file-stack normalizers live in Contracts
    // (FileStackOptionKinds, batch 45); these historical overloads delegate.
    public static string NormalizeFileStackGroupBy(string? groupBy) =>
        FileStackOptionKinds.NormalizeGroupBy(groupBy);

    public static int NormalizeFileStackThreshold(int threshold) =>
        FileStackOptionKinds.NormalizeThreshold(threshold);

    public static string NormalizeFileStackOrderBy(string? orderBy) =>
        FileStackOptionKinds.NormalizeOrderBy(orderBy);

    public static string NormalizeFileStackOpenMode(string? openMode) =>
        FileStackOptionKinds.NormalizeOpenMode(openMode);

    public static string NormalizeFileStackPopoverLayout(string? layout) =>
        FileStackOptionKinds.NormalizePopoverLayout(layout);

    public static string NormalizeFileStackPopoverStyle(string? style) =>
        FileStackOptionKinds.NormalizePopoverStyle(style);

    public static string NormalizeFileStackUnmatchedBehavior(string? behavior) =>
        FileStackOptionKinds.NormalizeUnmatchedBehavior(behavior);

    public static IReadOnlyList<string> NormalizeFileStackExtensions(
        IEnumerable<string>? extensions) =>
        FileStackOptionKinds.NormalizeExtensions(extensions);

    private static bool FileStackCustomRulesEqual(
        IReadOnlyList<FileStackCustomRule> left,
        IReadOnlyList<FileStackCustomRule> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        for (int index = 0; index < left.Count; index++)
        {
            FileStackCustomRule leftRule = left[index];
            FileStackCustomRule rightRule = right[index];
            if (!string.Equals(leftRule.Id, rightRule.Id, StringComparison.Ordinal) ||
                !string.Equals(leftRule.Name, rightRule.Name, StringComparison.Ordinal) ||
                !leftRule.Extensions.SequenceEqual(
                    rightRule.Extensions,
                    StringComparer.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool NormalizeHotkeySettings(AppSettings settings)
    {
        bool changed = false;
        if (!Enum.IsDefined(settings.GlobalHotkeyActivationKind))
        {
            settings.GlobalHotkeyActivationKind = DefaultGlobalHotkeyActivationKind;
            changed = true;
        }

        int normalizedModifiers = (int)((Models.HotkeyModifierKeys)settings.GlobalHotkeyModifiers &
            (Models.HotkeyModifierKeys.Alt |
             Models.HotkeyModifierKeys.Control |
             Models.HotkeyModifierKeys.Shift |
             Models.HotkeyModifierKeys.Windows));

        if (settings.GlobalHotkeyModifiers != normalizedModifiers)
        {
            settings.GlobalHotkeyModifiers = normalizedModifiers;
            changed = true;
        }


        var globalActivation = GlobalHotkeyService.NormalizeActivation(
            settings.Core.GlobalHotkeyActivationKind,
            settings.Core.GlobalHotkeyModifiers,
            settings.Core.GlobalHotkeyKey);
        if (!GlobalHotkeyService.IsValidActivation(globalActivation))
        {
            settings.GlobalHotkeyActivationKind = DefaultGlobalHotkeyActivationKind;
            settings.GlobalHotkeyModifiers = DefaultGlobalHotkeyModifiers;
            settings.GlobalHotkeyKey = DefaultGlobalHotkeyKey;
            changed = true;
        }

        // Normalize the search hotkey modifiers.
        int searchNormalizedModifiers = (int)((Models.HotkeyModifierKeys)settings.SearchHotkeyModifiers &
            (Models.HotkeyModifierKeys.Alt |
             Models.HotkeyModifierKeys.Control |
             Models.HotkeyModifierKeys.Shift |
             Models.HotkeyModifierKeys.Windows));
        if (!Enum.IsDefined(settings.Search.SearchHotkeyActivationKind))
        {
            settings.Search.SearchHotkeyActivationKind = Models.HotkeyActivationKind.Chord;
            changed = true;
        }
        if (settings.SearchHotkeyModifiers != searchNormalizedModifiers)
        {
            settings.SearchHotkeyModifiers = searchNormalizedModifiers;
            changed = true;
        }

        // Alt+Space rides the opt-in reserved hook and can only belong to one
        // hotkey at a time. When the main hotkey owns it, reset a saved Alt+Space
        // search gesture to the working default (Alt+D) so search stays usable.
        var searchModifiers = (Models.HotkeyModifierKeys)settings.SearchHotkeyModifiers;
        if (settings.Core.GlobalHotkeyEnabled && settings.SearchHotkeyKey == 0x20 && searchModifiers == Models.HotkeyModifierKeys.Alt &&
            settings.GlobalHotkeyActivationKind == Models.HotkeyActivationKind.Chord &&
            settings.GlobalHotkeyModifiers == (int)Models.HotkeyModifierKeys.Alt &&
            settings.GlobalHotkeyKey == 0x20)
        {
            settings.SearchHotkeyModifiers = (int)Models.HotkeyModifierKeys.Alt;
            settings.Search.SearchHotkeyActivationKind = Models.HotkeyActivationKind.Chord;
            settings.SearchHotkeyKey = 0x44; // D
            changed = true;
        }

        var normalizedGlobalActivation = GlobalHotkeyService.NormalizeActivation(
            settings.Core.GlobalHotkeyActivationKind,
            settings.Core.GlobalHotkeyModifiers,
            settings.Core.GlobalHotkeyKey);
        var normalizedSearchActivation = GlobalHotkeyService.NormalizeActivation(
            settings.Search.SearchHotkeyActivationKind,
            settings.Search.SearchHotkeyModifiers,
            settings.Search.SearchHotkeyKey);
        if (!GlobalHotkeyService.IsValidActivation(normalizedSearchActivation) ||
            (settings.Core.GlobalHotkeyEnabled &&
             GlobalHotkeyService.DoActivationsConflict(normalizedSearchActivation, normalizedGlobalActivation)))
        {
            settings.Search.SearchHotkeyActivationKind = Models.HotkeyActivationKind.Chord;
            settings.Search.SearchHotkeyModifiers = (int)Models.HotkeyModifierKeys.Alt;
            settings.Search.SearchHotkeyKey = 0x44; // D
            changed = true;
        }

        return changed;
    }

    private static bool NormalizeSearchSettings(AppSettings settings) =>
        settings.Search.Normalize(DefaultSearchMaxResults);

    private static bool NormalizeClipboardSettings(AppSettings settings, bool reconcileRecording = true)
    {
        bool changed = false;
        ClipboardSettingsSlice clipboard = settings.Clipboard;

        if (clipboard.ClipboardMaxImageSizeMb is not (8 or 16 or 32 or 64))
        {
            clipboard.ClipboardMaxImageSizeMb = 32;
            changed = true;
        }

        if (clipboard.ClipboardMaxTextSizeMb is not (1 or 4 or 16))
        {
            clipboard.ClipboardMaxTextSizeMb = 4;
            changed = true;
        }

        string clickBehavior = clipboard.ClipboardClickBehavior?.Trim() ?? ClipboardSettingsSlice.ClickCopyOnSinglePasteOnDouble;
        if (clickBehavior is not (
            ClipboardSettingsSlice.ClickCopyOnSinglePasteOnDouble or
            ClipboardSettingsSlice.ClickPasteOnSingle or
            ClipboardSettingsSlice.ClickCopyOnDouble or
            ClipboardSettingsSlice.ClickCopyOnSingle))
        {
            clickBehavior = ClipboardSettingsSlice.ClickCopyOnSinglePasteOnDouble;
        }

        if (!string.Equals(clipboard.ClipboardClickBehavior, clickBehavior, StringComparison.Ordinal))
        {
            clipboard.ClipboardClickBehavior = clickBehavior;
            changed = true;
        }

        string viewMode = clipboard.ClipboardViewMode?.Trim() ?? ClipboardSettingsSlice.ViewModeStandard;
        if (viewMode is not (
            ClipboardSettingsSlice.ViewModeStandard or
            ClipboardSettingsSlice.ViewModeCompact))
        {
            viewMode = ClipboardSettingsSlice.ViewModeStandard;
        }

        if (!string.Equals(clipboard.ClipboardViewMode, viewMode, StringComparison.Ordinal))
        {
            clipboard.ClipboardViewMode = viewMode;
            changed = true;
        }

        string tabDisplayMode = ClipboardSettingsSlice.NormalizeTabDisplayMode(clipboard.ClipboardTabDisplayMode);
        if (!string.Equals(clipboard.ClipboardTabDisplayMode, tabDisplayMode, StringComparison.Ordinal))
        {
            clipboard.ClipboardTabDisplayMode = tabDisplayMode;
            changed = true;
        }

        string tabLayout = ClipboardSettingsSlice.NormalizeTabLayout(clipboard.ClipboardTabLayout);
        if (!string.Equals(clipboard.ClipboardTabLayout, tabLayout, StringComparison.Ordinal))
        {
            clipboard.ClipboardTabLayout = tabLayout;
            changed = true;
        }

        string density = clipboard.ClipboardCardDensity?.Trim() ?? ClipboardSettingsSlice.DensityStandard;
        if (density is not (
            ClipboardSettingsSlice.DensityCompact or
            ClipboardSettingsSlice.DensityStandard or
            ClipboardSettingsSlice.DensityRelaxed))
        {
            density = ClipboardSettingsSlice.DensityStandard;
        }

        if (!string.Equals(clipboard.ClipboardCardDensity, density, StringComparison.Ordinal))
        {
            clipboard.ClipboardCardDensity = density;
            changed = true;
        }

        string secretMode = clipboard.ClipboardSensitiveProtectionMode?.Trim() ?? ClipboardSettingsSlice.SecretProtectionMask;
        if (secretMode is not (
            ClipboardSettingsSlice.SecretProtectionMask or
            ClipboardSettingsSlice.SecretProtectionSkip or
            ClipboardSettingsSlice.SecretProtectionNone))
        {
            secretMode = ClipboardSettingsSlice.SecretProtectionMask;
        }

        if (!string.Equals(clipboard.ClipboardSensitiveProtectionMode, secretMode, StringComparison.Ordinal))
        {
            clipboard.ClipboardSensitiveProtectionMode = secretMode;
            changed = true;
        }

        if (clipboard.ClipboardMaxItems is not (100 or 200 or 500 or 1000 or 2000))
        {
            clipboard.ClipboardMaxItems = 500;
            changed = true;
        }

        if (clipboard.ClipboardRetentionDays is not (0 or 1 or 7 or 30 or 90))
        {
            clipboard.ClipboardRetentionDays = 30;
            changed = true;
        }

        // On startup, reconcile only after the device layout is loaded.
        changed |= reconcileRecording && ClipboardRecordingPolicy.RepairClipboardWidgetRequiresRecording(settings);

        if (!Enum.IsDefined(clipboard.ClipboardHotkeyActivationKind))
        {
            clipboard.ClipboardHotkeyActivationKind = HotkeyActivationKind.Chord;
            changed = true;
        }

        int clipboardNormalizedModifiers = (int)((HotkeyModifierKeys)clipboard.ClipboardHotkeyModifiers &
            (HotkeyModifierKeys.Alt |
             HotkeyModifierKeys.Control |
             HotkeyModifierKeys.Shift |
             HotkeyModifierKeys.Windows));
        if (clipboard.ClipboardHotkeyModifiers != clipboardNormalizedModifiers)
        {
            clipboard.ClipboardHotkeyModifiers = clipboardNormalizedModifiers;
            changed = true;
        }

        GlobalHotkeyActivation normalizedHotkey = GlobalHotkeyService.NormalizeActivation(
            clipboard.ClipboardHotkeyActivationKind,
            clipboard.ClipboardHotkeyModifiers,
            clipboard.ClipboardHotkeyKey);
        if (!GlobalHotkeyService.IsValidActivation(normalizedHotkey))
        {
            normalizedHotkey = GlobalHotkeyActivation.FromChord(new GlobalHotkeyGesture(
                HotkeyModifierKeys.Alt,
                ClipboardSettingsSlice.DefaultHotkeyKey));
        }

        if (clipboard.ClipboardHotkeyActivationKind != normalizedHotkey.Kind ||
            clipboard.ClipboardHotkeyModifiers != (int)normalizedHotkey.Gesture.Modifiers ||
            clipboard.ClipboardHotkeyKey != normalizedHotkey.Gesture.VirtualKey)
        {
            clipboard.ClipboardHotkeyActivationKind = normalizedHotkey.Kind;
            clipboard.ClipboardHotkeyModifiers = (int)normalizedHotkey.Gesture.Modifiers;
            clipboard.ClipboardHotkeyKey = normalizedHotkey.Gesture.VirtualKey;
            changed = true;
        }

        string popupPlacement = clipboard.ClipboardPopupPlacementMode?.Trim() ?? ClipboardSettingsSlice.PopupFollowCaret;
        if (popupPlacement is not (
            ClipboardSettingsSlice.PopupFollowCaret or
            ClipboardSettingsSlice.PopupFollowMouse or
            ClipboardSettingsSlice.PopupScreenCenter))
        {
            popupPlacement = ClipboardSettingsSlice.PopupFollowCaret;
        }

        if (!string.Equals(clipboard.ClipboardPopupPlacementMode, popupPlacement, StringComparison.Ordinal))
        {
            clipboard.ClipboardPopupPlacementMode = popupPlacement;
            changed = true;
        }

        string doubleCopy = clipboard.ClipboardDoubleCopyAction?.Trim() ?? ClipboardSettingsSlice.DoubleCopyNone;
        if (doubleCopy is not (
            ClipboardSettingsSlice.DoubleCopyNone or
            ClipboardSettingsSlice.DoubleCopyPin or
            ClipboardSettingsSlice.DoubleCopyQuickCapture))
        {
            doubleCopy = ClipboardSettingsSlice.DoubleCopyNone;
        }

        if (!string.Equals(clipboard.ClipboardDoubleCopyAction, doubleCopy, StringComparison.Ordinal))
        {
            clipboard.ClipboardDoubleCopyAction = doubleCopy;
            changed = true;
        }

        if (clipboard.ClipboardExcludedApps is null)
        {
            clipboard.ClipboardExcludedApps = [];
            changed = true;
        }
        else
        {
            var normalizedApps = clipboard.ClipboardExcludedApps
                .Where(entry => !string.IsNullOrWhiteSpace(entry))
                .Select(entry => entry.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (normalizedApps.Count != clipboard.ClipboardExcludedApps.Count ||
                !normalizedApps.SequenceEqual(clipboard.ClipboardExcludedApps, StringComparer.Ordinal))
            {
                clipboard.ClipboardExcludedApps = normalizedApps;
                changed = true;
            }
        }

        return changed;
    }

    private static bool NormalizeQuickCaptureSettings(AppSettings settings)
    {
        bool changed = false;

        int normalizedPreviewLineCount = NormalizeItemPreviewLineCount(
            settings.QuickCaptureItemPreviewLineCount);
        if (settings.QuickCaptureItemPreviewLineCount != normalizedPreviewLineCount)
        {
            settings.QuickCaptureItemPreviewLineCount = normalizedPreviewLineCount;
            changed = true;
        }

        string normalizedEnterBehavior = NormalizeEditorEnterBehavior(
            settings.QuickCaptureEditorEnterBehavior);
        if (!string.Equals(
                settings.QuickCaptureEditorEnterBehavior,
                normalizedEnterBehavior,
                StringComparison.Ordinal))
        {
            settings.QuickCaptureEditorEnterBehavior = normalizedEnterBehavior;
            changed = true;
        }

        string normalizedFormat = NormalizeQuickCaptureFormat(settings.QuickCaptureDefaultFormat);
        if (!string.Equals(settings.QuickCaptureDefaultFormat, normalizedFormat, StringComparison.Ordinal))
        {
            settings.QuickCaptureDefaultFormat = normalizedFormat;
            changed = true;
        }

        string normalizedWideLayout = NormalizeQuickCaptureWideLayout(settings.QuickCaptureWideLayout);
        if (!string.Equals(settings.QuickCaptureWideLayout, normalizedWideLayout, StringComparison.Ordinal))
        {
            settings.QuickCaptureWideLayout = normalizedWideLayout;
            changed = true;
        }

        string normalizedWideOpenMode = NormalizeQuickCaptureWideOpenMode(settings.QuickCaptureWideOpenMode);
        if (!string.Equals(settings.QuickCaptureWideOpenMode, normalizedWideOpenMode, StringComparison.Ordinal))
        {
            settings.QuickCaptureWideOpenMode = normalizedWideOpenMode;
            changed = true;
        }

        int normalizedLimit = QuickCaptureService.NormalizeRecentLimit(settings.QuickCaptureRecentLimit);
        if (settings.QuickCaptureRecentLimit != normalizedLimit)
        {
            settings.QuickCaptureRecentLimit = normalizedLimit;
            changed = true;
        }

        string normalizedLastFileWidgetId = string.IsNullOrWhiteSpace(settings.LastQuickCaptureFileWidgetId)
            ? string.Empty
            : settings.LastQuickCaptureFileWidgetId.Trim();
        if (!string.Equals(settings.LastQuickCaptureFileWidgetId, normalizedLastFileWidgetId, StringComparison.Ordinal))
        {
            settings.LastQuickCaptureFileWidgetId = normalizedLastFileWidgetId;
            changed = true;
        }

        string normalizedDefaultView = NormalizeQuickCaptureDefaultView(
            settings.QuickCaptureDefaultView);
        if (settings.QuickCaptureDefaultView != normalizedDefaultView)
        {
            settings.QuickCaptureDefaultView = normalizedDefaultView;
            changed = true;
        }

        if (!settings.QuickCaptureShowRecordsTab &&
            !settings.QuickCaptureShowPinnedTab)
        {
            settings.QuickCaptureShowRecordsTab = true;
            changed = true;
        }

        if (!IsQuickCaptureTabVisible(settings, settings.QuickCaptureDefaultView))
        {
            settings.QuickCaptureDefaultView = GetFirstVisibleQuickCaptureTab(settings);
            changed = true;
        }

        string normalizedTabStyle = NormalizeWidgetTabStyle(settings.QuickCaptureTabStyle);
        if (!string.Equals(settings.QuickCaptureTabStyle, normalizedTabStyle, StringComparison.Ordinal))
        {
            settings.QuickCaptureTabStyle = normalizedTabStyle;
            changed = true;
        }

        return changed;
    }

    private static bool ClearRetiredQuickCaptureClipboardFlags(AppSettings settings)
    {
        var capture = settings.QuickCapture;
        if (!capture.QuickCaptureClipboardEnabled && !capture.QuickCaptureImageClipboardEnabled)
            return false;

        capture.QuickCaptureClipboardEnabled = false;
        capture.QuickCaptureImageClipboardEnabled = false;
        return true;
    }

    internal static bool NormalizeTodoSettings(AppSettings settings)
    {
        bool changed = false;

        string normalizedLayoutMode = NormalizeTodoLayoutMode(
            settings.TodoLayoutMode,
            settings.TodoUseWideDetailPane);
        if (!string.Equals(settings.TodoLayoutMode, normalizedLayoutMode, StringComparison.Ordinal))
        {
            settings.TodoLayoutMode = normalizedLayoutMode;
            changed = true;
        }

        bool legacyWideDetailValue = normalizedLayoutMode != TodoLayoutModeSinglePane;
        if (settings.TodoUseWideDetailPane != legacyWideDetailValue)
        {
            settings.TodoUseWideDetailPane = legacyWideDetailValue;
            changed = true;
        }

        int normalizedPreviewLineCount = NormalizeItemPreviewLineCount(
            settings.TodoItemPreviewLineCount);
        if (settings.TodoItemPreviewLineCount != normalizedPreviewLineCount)
        {
            settings.TodoItemPreviewLineCount = normalizedPreviewLineCount;
            changed = true;
        }

        string normalizedEnterBehavior = NormalizeEditorEnterBehavior(
            settings.TodoEditorEnterBehavior);
        if (!string.Equals(
                settings.TodoEditorEnterBehavior,
                normalizedEnterBehavior,
                StringComparison.Ordinal))
        {
            settings.TodoEditorEnterBehavior = normalizedEnterBehavior;
            changed = true;
        }

        if (settings.TodoNewTaskPosition != NormalizeTodoNewTaskPosition(
                settings.TodoNewTaskPosition))
        {
            settings.TodoNewTaskPosition = TodoNewTaskPositionTop;
            changed = true;
        }

        if (settings.TodoDefaultFilter != NormalizeTodoDefaultFilter(
                settings.TodoDefaultFilter))
        {
            settings.TodoDefaultFilter = TodoDefaultFilterAll;
            changed = true;
        }

        if (!settings.TodoShowAllTab &&
            !settings.TodoShowActiveTab &&
            !settings.TodoShowTodayTab &&
            !settings.Todo.TodoShowOverdueTab &&
            !settings.TodoShowThisWeekTab &&
            !settings.TodoShowThisMonthTab &&
            !settings.TodoShowImportantTab &&
            !settings.TodoShowCompletedTab)
        {
            settings.TodoShowAllTab = true;
            changed = true;
        }

        if (!IsTodoTabVisible(settings, settings.TodoDefaultFilter))
        {
            settings.TodoDefaultFilter = GetFirstVisibleTodoTab(settings);
            changed = true;
        }

        int normalizedReminderOffset = NormalizeTodoReminderOffsetMinutes(settings.TodoDefaultReminderOffsetMinutes);
        if (settings.TodoDefaultReminderOffsetMinutes != normalizedReminderOffset)
        {
            settings.TodoDefaultReminderOffsetMinutes = normalizedReminderOffset;
            changed = true;
        }

        int normalizedAllDayReminderMinutes = NormalizeTodoAllDayReminderTimeMinutes(settings.Todo.TodoAllDayReminderTimeMinutes);
        if (settings.Todo.TodoAllDayReminderTimeMinutes != normalizedAllDayReminderMinutes)
        {
            settings.Todo.TodoAllDayReminderTimeMinutes = normalizedAllDayReminderMinutes;
            changed = true;
        }

        string normalizedTabStyle = NormalizeWidgetTabStyle(settings.TodoTabStyle);
        if (!string.Equals(settings.TodoTabStyle, normalizedTabStyle, StringComparison.Ordinal))
        {
            settings.TodoTabStyle = normalizedTabStyle;
            changed = true;
        }

        return changed;
    }

    public static string NormalizeTodoLayoutMode(
        string? mode,
        bool legacyUseWideDetailPane = true) =>
        TodoOptionKinds.NormalizeLayoutMode(mode, legacyUseWideDetailPane);

    public static int NormalizeItemPreviewLineCount(int lineCount) =>
        QuickCaptureOptionKinds.NormalizeItemPreviewLineCount(lineCount);

    public static string NormalizeEditorEnterBehavior(string? behavior) =>
        QuickCaptureOptionKinds.NormalizeEnterBehavior(behavior);

    public static bool ShouldSubmitEditorOnEnter(string? behavior, bool controlPressed) =>
        NormalizeEditorEnterBehavior(behavior) == EditorEnterBehaviorEnterSaves
            ? !controlPressed
            : controlPressed;

    public static string NormalizeTodoNewTaskPosition(string? position) =>
        TodoOptionKinds.NormalizeNewTaskPosition(position);

    public static string NormalizeWidgetTabStyle(string? style) =>
        QuickCaptureOptionKinds.NormalizeTabStyle(style);

    public static string NormalizeQuickCaptureFormat(string? format) =>
        QuickCaptureOptionKinds.NormalizeFormat(format);

    public static TextContentFormat ResolveQuickCaptureEditorContentFormat(string? format) =>
        NormalizeQuickCaptureFormat(format) == QuickCaptureFormatPlainText
            ? TextContentFormat.PlainText
            : TextContentFormat.Markdown;

    public static string NormalizeQuickCaptureWideLayout(string? layout) =>
        QuickCaptureOptionKinds.NormalizeWideLayout(layout);

    public static string NormalizeQuickCaptureWideOpenMode(string? mode) =>
        QuickCaptureOptionKinds.NormalizeWideOpenMode(mode);

    public static string NormalizeQuickCaptureDefaultView(string? view) =>
        QuickCaptureOptionKinds.NormalizeDefaultView(view);

    public static bool IsQuickCaptureTabVisible(AppSettings settings, string? view) => view switch
    {
        QuickCaptureDefaultViewPinned => settings.QuickCaptureShowPinnedTab,
        _ => settings.QuickCaptureShowRecordsTab
    };

    public static string GetFirstVisibleQuickCaptureTab(AppSettings settings)
    {
        if (settings.QuickCaptureShowRecordsTab) return QuickCaptureDefaultViewRecords;
        if (settings.QuickCaptureShowPinnedTab) return QuickCaptureDefaultViewPinned;
        return QuickCaptureDefaultViewRecords;
    }

    public static string NormalizeTodoDefaultFilter(string? filter) =>
        TodoOptionKinds.NormalizeDefaultFilter(filter);

    public static bool IsTodoTabVisible(AppSettings settings, string? filter) =>
        IsTodoTabVisible(settings.Todo, filter);

    public static bool IsTodoTabVisible(TodoSettingsSlice todo, string? filter) => filter switch
    {
        TodoDefaultFilterActive => todo.TodoShowActiveTab,
        TodoDefaultFilterToday => todo.TodoShowTodayTab,
        TodoDefaultFilterOverdue => todo.TodoShowOverdueTab,
        TodoDefaultFilterThisWeek => todo.TodoShowThisWeekTab,
        TodoDefaultFilterThisMonth => todo.TodoShowThisMonthTab,
        TodoDefaultFilterImportant => todo.TodoShowImportantTab,
        TodoDefaultFilterCompleted => todo.TodoShowCompletedTab,
        _ => todo.TodoShowAllTab
    };

    public static string GetFirstVisibleTodoTab(AppSettings settings) =>
        GetFirstVisibleTodoTab(settings.Todo);

    public static string GetFirstVisibleTodoTab(TodoSettingsSlice todo)
    {
        if (todo.TodoShowAllTab) return TodoDefaultFilterAll;
        if (todo.TodoShowActiveTab) return TodoDefaultFilterActive;
        if (todo.TodoShowTodayTab) return TodoDefaultFilterToday;
        if (todo.TodoShowOverdueTab) return TodoDefaultFilterOverdue;
        if (todo.TodoShowThisWeekTab) return TodoDefaultFilterThisWeek;
        if (todo.TodoShowThisMonthTab) return TodoDefaultFilterThisMonth;
        if (todo.TodoShowImportantTab) return TodoDefaultFilterImportant;
        if (todo.TodoShowCompletedTab) return TodoDefaultFilterCompleted;
        return TodoDefaultFilterAll;
    }

    public static int NormalizeTodoReminderOffsetMinutes(int minutes) =>
        TodoOptionKinds.NormalizeReminderOffsetMinutes(minutes);

    public static int NormalizeTodoAllDayReminderTimeMinutes(int minutes) =>
        TodoOptionKinds.NormalizeAllDayReminderTimeMinutes(minutes);

    internal static bool NormalizeWeatherSettings(AppSettings settings)
    {
        bool changed = WeatherPlaceBook.Normalize(settings.Weather);

        string normalizedTempUnit = settings.WeatherTemperatureUnit is WeatherTemperatureUnitFahrenheit
            ? WeatherTemperatureUnitFahrenheit
            : WeatherTemperatureUnitCelsius;
        if (!string.Equals(settings.WeatherTemperatureUnit, normalizedTempUnit, StringComparison.Ordinal))
        {
            settings.WeatherTemperatureUnit = normalizedTempUnit;
            changed = true;
        }

        string normalizedWindUnit = settings.WeatherWindSpeedUnit is WeatherWindSpeedUnitMs or WeatherWindSpeedUnitMph
            ? settings.WeatherWindSpeedUnit
            : WeatherWindSpeedUnitKmh;
        if (!string.Equals(settings.WeatherWindSpeedUnit, normalizedWindUnit, StringComparison.Ordinal))
        {
            settings.WeatherWindSpeedUnit = normalizedWindUnit;
            changed = true;
        }

        string normalizedView = settings.WeatherDefaultView is WeatherDefaultViewWeek
            ? WeatherDefaultViewWeek
            : WeatherDefaultViewToday;
        if (!string.Equals(settings.WeatherDefaultView, normalizedView, StringComparison.Ordinal))
        {
            settings.WeatherDefaultView = normalizedView;
            changed = true;
        }

        string normalizedSkin = settings.WeatherSkin is WeatherSkinRich
            ? WeatherSkinRich
            : WeatherSkinStandard;
        if (!string.Equals(settings.WeatherSkin, normalizedSkin, StringComparison.Ordinal))
        {
            settings.WeatherSkin = normalizedSkin;
            changed = true;
        }

        string normalizedIconStyle = WeatherOptionKinds.NormalizeIconStyle(settings.WeatherIconStyle);
        if (!string.Equals(settings.WeatherIconStyle, normalizedIconStyle, StringComparison.Ordinal))
        {
            settings.WeatherIconStyle = normalizedIconStyle;
            changed = true;
        }

        string normalizedDataSource = settings.WeatherDataSource is WeatherDataSourceOpenMeteo
            ? WeatherDataSourceOpenMeteo
            : WeatherDataSourceMsn;
        if (!string.Equals(settings.WeatherDataSource, normalizedDataSource, StringComparison.Ordinal))
        {
            settings.WeatherDataSource = normalizedDataSource;
            changed = true;
        }

        int clampedRefresh = Math.Clamp(
            settings.WeatherRefreshIntervalMinutes,
            WeatherRefreshMinMinutes,
            WeatherRefreshMaxMinutes);
        if (settings.WeatherRefreshIntervalMinutes != clampedRefresh)
        {
            settings.WeatherRefreshIntervalMinutes = clampedRefresh;
            changed = true;
        }

        return changed;
    }

    private static bool NormalizeDeletionSettings(AppSettings settings)
    {
        int beforeIds = settings.DeletedWidgetIds.Count;
        var deletedSet = new HashSet<string>(beforeIds, StringComparer.Ordinal);
        var normalizedDeletedIds = new List<string>(beforeIds);
        for (int i = 0; i < beforeIds; i++)
        {
            string? id = settings.DeletedWidgetIds[i];
            if (!string.IsNullOrWhiteSpace(id) && deletedSet.Add(id))
            {
                normalizedDeletedIds.Add(id);
            }
        }

        settings.DeletedWidgetIds = normalizedDeletedIds;
        bool changed = settings.DeletedWidgetIds.Count != beforeIds;

        int removed = deletedSet.Count > 0
            ? settings.Widgets.RemoveAll(widget => deletedSet.Contains(widget.Id))
            : 0;
        if (removed > 0)
        {
            changed = true;
        }

        int staleRemoved = settings.Widgets.RemoveAll(widget => IsStaleHiddenWidget(settings, widget));
        if (staleRemoved > 0)
        {
            changed = true;
        }

        return changed;
    }

    private static bool PruneWidgetFileAddedAtEntries(WidgetConfig widget)
    {
        const int maxTrackedAddedAtEntries = 2048;
        if (widget.FileAddedAtByPath is null)
        {
            widget.FileAddedAtByPath = [];
            return true;
        }

        if (widget.WidgetKind != WidgetKind.File)
        {
            if (widget.FileAddedAtByPath.Count == 0)
            {
                return false;
            }

            widget.FileAddedAtByPath.Clear();
            return true;
        }

        bool changed = false;
        foreach (string emptyKey in widget.FileAddedAtByPath.Keys
                     .Where(string.IsNullOrWhiteSpace)
                     .ToList())
        {
            widget.FileAddedAtByPath.Remove(emptyKey);
            changed = true;
        }

        if (widget.FileAddedAtByPath.Count > maxTrackedAddedAtEntries)
        {
            var retained = widget.FileAddedAtByPath
                .OrderByDescending(pair => pair.Value)
                .Take(maxTrackedAddedAtEntries)
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
            widget.FileAddedAtByPath = retained;
            changed = true;
        }

        return changed;
    }

    private static bool IsStaleHiddenWidget(AppSettings settings, WidgetConfig widget)
    {
        if (widget.WidgetKind != WidgetKind.File ||
            widget.IsVisible ||
            widget.IsDisabled ||
            !string.IsNullOrEmpty(widget.MappedFolderPath))
        {
            return false;
        }

        bool hasGenericName =
            string.Equals(widget.Name, "New Widget", StringComparison.Ordinal) ||
            string.Equals(widget.Name, "Deskbox", StringComparison.Ordinal) ||
            string.Equals(widget.Name, "\u65B0\u5EFA\u7EC4\u4EF6", StringComparison.Ordinal) ||
            string.Equals(widget.Name, "\u65B0\u5EFA\u5C0F\u7EC4\u4EF6", StringComparison.Ordinal);

        if (!hasGenericName)
        {
            return false;
        }

        return Math.Abs(widget.X - 100) < 0.01 &&
               Math.Abs(widget.Y - 100) < 0.01 &&
               Math.Abs(widget.Width - settings.DefaultWidgetWidth) < 0.01 &&
               Math.Abs(widget.Height - settings.DefaultWidgetHeight) < 0.01;
    }
}
