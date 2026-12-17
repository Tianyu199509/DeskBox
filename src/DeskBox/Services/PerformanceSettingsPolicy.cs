using DeskBox.Contracts;
using DeskBox.Models;

namespace DeskBox.Services;

public readonly record struct EffectivePerformanceSettings(
    string Mode,
    int HiddenCacheCleanupDelaySeconds,
    int HiddenDeepCleanupDelaySeconds,
    bool AllowTextMarqueeAnimations,
    bool AllowVinylRotationAnimations,
    bool AllowGlanceImageAutoRotation,
    bool AllowCompactAmbientAnimations,
    int VisibleIdleCacheCleanupDelaySeconds,
    int TransientWindowReleaseDelaySeconds,
    string CacheBudget,
    string HiddenCacheCleanupScope,
    bool KeepCapsuleContentWarm = false)
{
    public bool AllowContinuousDecorativeAnimations =>
        AllowTextMarqueeAnimations ||
        AllowVinylRotationAnimations ||
        AllowGlanceImageAutoRotation ||
        AllowCompactAmbientAnimations;
}

/// <summary>
/// Resolves the user-facing performance preset into narrowly scoped runtime
/// behavior. Interaction, capsule expansion, and widget show/hide animations
/// are intentionally outside this policy.
/// </summary>
public static class PerformanceSettingsPolicy
{
    public const string ModeBestVisual = "BestVisual";
    public const string ModeResponsive = PerformanceOptionKinds.ModeResponsive;
    public const string ModeBalanced = PerformanceOptionKinds.ModeBalanced;
    public const string ModeResourceSaver = PerformanceOptionKinds.ModeResourceSaver;
    public const string ModeCustom = PerformanceOptionKinds.ModeCustom;

    public const string DecorativeAnimationTextMarquee =
        PerformanceOptionKinds.DecorativeAnimationTextMarquee;
    public const string DecorativeAnimationVinylRotation =
        PerformanceOptionKinds.DecorativeAnimationVinylRotation;
    public const string DecorativeAnimationGlanceRotation =
        PerformanceOptionKinds.DecorativeAnimationGlanceRotation;
    public const string DecorativeAnimationCompactAmbient =
        PerformanceOptionKinds.DecorativeAnimationCompactAmbient;

    public static IReadOnlyList<string> SupportedDecorativeAnimationOptions =>
        PerformanceOptionKinds.SupportedDecorativeAnimationOptions;

    public const string CacheBudgetSmall = PerformanceOptionKinds.CacheBudgetSmall;
    public const string CacheBudgetBalanced = PerformanceOptionKinds.CacheBudgetBalanced;
    public const string CacheBudgetLarge = PerformanceOptionKinds.CacheBudgetLarge;

    public const string HiddenCacheCleanupScopeWarm =
        PerformanceOptionKinds.HiddenCacheCleanupScopeWarm;
    public const string HiddenCacheCleanupScopeAllRecreatable =
        PerformanceOptionKinds.HiddenCacheCleanupScopeAllRecreatable;

    public const int CleanupNever = PerformanceOptionKinds.CleanupOff;
    public const int CleanupAfter10Seconds = PerformanceOptionKinds.CleanupAfter10Seconds;
    public const int CleanupAfter30Seconds = PerformanceOptionKinds.CleanupAfter30Seconds;
    public const int CleanupAfter1Minute = PerformanceOptionKinds.CleanupAfter1Minute;
    public const int CleanupAfter2Minutes = PerformanceOptionKinds.CleanupAfter2Minutes;
    public const int CleanupAfter5Minutes = PerformanceOptionKinds.CleanupAfter5Minutes;
    public const int CleanupAfter10Minutes = PerformanceOptionKinds.CleanupAfter10Minutes;
    public const int CleanupAfter15Minutes = PerformanceOptionKinds.CleanupAfter15Minutes;

    public const string DefaultMode = ModeResourceSaver;
    public const int DefaultHiddenCacheCleanupDelaySeconds = CleanupAfter30Seconds;
    public const int DefaultVisibleIdleCacheCleanupDelaySeconds = CleanupAfter15Minutes;
    public const int DefaultTransientWindowReleaseDelaySeconds = CleanupAfter2Minutes;
    public const string DefaultCacheBudget = CacheBudgetSmall;
    public const string DefaultHiddenCacheCleanupScope =
        HiddenCacheCleanupScopeAllRecreatable;
    public const bool DefaultIdleWorkingSetTrimEnabled = true;
    public const int DefaultIdleWorkingSetTrimDelaySeconds = CleanupAfter10Seconds;
    public const bool DefaultImmediateHiddenWorkingSetTrimEnabled = true;
    public const bool DefaultQuiescenceWorkingSetTrimEnabled = true;
    public const bool DefaultContinuousDecorativeAnimationsEnabled = true;
    public const bool DefaultTextMarqueeAnimationsEnabled = true;
    public const bool DefaultVinylRotationAnimationsEnabled = true;
    public const bool DefaultGlanceImageAutoRotationEnabled = true;
    public const bool DefaultCompactAmbientAnimationsEnabled = true;
    public const bool DefaultKeepCapsuleContentWarm = true;

    private static readonly EffectivePerformanceSettings s_resourceSaverPreset = new(
        ModeResourceSaver,
        CleanupAfter30Seconds,
        CleanupAfter1Minute,
        DefaultTextMarqueeAnimationsEnabled,
        DefaultVinylRotationAnimationsEnabled,
        DefaultGlanceImageAutoRotationEnabled,
        DefaultCompactAmbientAnimationsEnabled,
        DefaultVisibleIdleCacheCleanupDelaySeconds,
        CleanupAfter2Minutes,
        CacheBudgetSmall,
        HiddenCacheCleanupScopeAllRecreatable,
        KeepCapsuleContentWarm: true);

    private static readonly EffectivePerformanceSettings s_balancedPreset = new(
        ModeBalanced,
        CleanupAfter30Seconds,
        CleanupAfter5Minutes,
        DefaultTextMarqueeAnimationsEnabled,
        DefaultVinylRotationAnimationsEnabled,
        DefaultGlanceImageAutoRotationEnabled,
        DefaultCompactAmbientAnimationsEnabled,
        CleanupAfter10Minutes,
        CleanupAfter10Minutes,
        CacheBudgetBalanced,
        HiddenCacheCleanupScopeWarm,
        KeepCapsuleContentWarm: true);

    // This is a new, bounded warm-cache policy. Old BestVisual values
    // retain their historical migration to Balanced.
    private static readonly EffectivePerformanceSettings s_responsivePreset = s_balancedPreset with
    {
        Mode = ModeResponsive,
        HiddenCacheCleanupDelaySeconds = CleanupAfter5Minutes,
        HiddenDeepCleanupDelaySeconds = CleanupAfter10Minutes,
        CacheBudget = CacheBudgetLarge
    };

    public static string NormalizeMode(string? mode) =>
        PerformanceOptionKinds.NormalizeMode(mode);

    public static string NormalizeCacheBudget(string? cacheBudget) =>
        PerformanceOptionKinds.NormalizeCacheBudget(cacheBudget);

    public static string NormalizeHiddenCacheCleanupScope(string? scope) =>
        PerformanceOptionKinds.NormalizeHiddenCacheCleanupScope(scope);

    public static int ResolveInactiveGroupContentCacheCapacity(
        string? cacheBudget)
    {
        return NormalizeCacheBudget(cacheBudget) switch
        {
            CacheBudgetSmall => 1,
            CacheBudgetLarge => 3,
            _ => 2
        };
    }

    /// <summary>
    /// Tier-1 residency capacity for inactive group member adapters
    /// (Adapter + ViewModel + directory watcher, without requiring a live XAML
    /// visual tree). Retaining all members of a group (up to 7 inactive + 1
    /// active = 8 max) eliminates <c>source=fresh</c> disk re-enumeration when
    /// cycling 3–8 tabs even under the Small cache budget.
    /// </summary>
    internal static int ResolveInactiveGroupAdapterResidencyCapacity() =>
        Math.Max(1, WidgetGroupSettings.MaximumMemberCount - 1);

    /// <summary>
    /// Tier-2 residency capacity for materialized XAML leaf views among
    /// inactive group members while the group host window is visible and
    /// expanded. Hardware-accelerated desktops keep at least 2 inactive tabs
    /// hot under Small (covering standard 3-tab groups with 0 ms visual swap),
    /// while software/RDP sessions cap off-screen visual trees to 1.
    /// </summary>
    internal static int ResolveVisibleExpandedGroupMaterializedViewCapacity(
        string? cacheBudget,
        bool isSoftwareOrRemoteSession)
    {
        if (isSoftwareOrRemoteSession)
        {
            return 1;
        }

        return NormalizeCacheBudget(cacheBudget) switch
        {
            CacheBudgetSmall => 2,
            CacheBudgetLarge => 4,
            _ => 3
        };
    }

    public static int NormalizeHiddenCacheCleanupDelaySeconds(int delaySeconds) =>
        delaySeconds == CleanupNever
            ? CleanupAfter5Minutes
            : delaySeconds is
            CleanupAfter30Seconds or
            CleanupAfter1Minute or
            CleanupAfter5Minutes
                ? delaySeconds
                : DefaultHiddenCacheCleanupDelaySeconds;

    /// <summary>
    /// Visible-idle cache cleanup accepts the shared delay list plus
    /// <see cref="CleanupNever"/>, which the settings page shows as "Off".
    /// </summary>
    public static int NormalizeVisibleIdleCacheCleanupDelaySeconds(
        int delaySeconds) =>
        delaySeconds == CleanupNever || IsSharedIdleDelay(delaySeconds)
            ? delaySeconds
            : DefaultVisibleIdleCacheCleanupDelaySeconds;

    /// <summary>
    /// Quiet time before the idle working-set trim. "Off" is stored in
    /// <see cref="PerformanceSettingsSlice.IdleWorkingSetTrimEnabled"/>, so
    /// this field only holds one of the shared finite delays.
    /// </summary>
    public static int NormalizeIdleWorkingSetTrimDelaySeconds(int delaySeconds) =>
        IsSharedIdleDelay(delaySeconds)
            ? delaySeconds
            : DefaultIdleWorkingSetTrimDelaySeconds;

    private static bool IsSharedIdleDelay(int delaySeconds) =>
        delaySeconds is
            CleanupAfter10Seconds or
            CleanupAfter30Seconds or
            CleanupAfter1Minute or
            CleanupAfter5Minutes or
            CleanupAfter10Minutes or
            CleanupAfter15Minutes;

    public static int NormalizeTransientWindowReleaseDelaySeconds(
        int delaySeconds) =>
        delaySeconds == CleanupNever
            ? CleanupAfter10Minutes
            : delaySeconds is
            CleanupAfter30Seconds or
            CleanupAfter1Minute or
            CleanupAfter2Minutes or
            CleanupAfter10Minutes
                ? delaySeconds
                : DefaultTransientWindowReleaseDelaySeconds;

    public static bool ResolveEffectiveKeepCapsuleContentWarm(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        // Both presets keep collapsed capsule content warm; only a Custom
        // mode honours the user's stored switch.
        return NormalizeMode(settings.Performance.PerformanceMode) switch
        {
            ModeCustom => settings.Performance.KeepCapsuleContentWarm,
            _ => true
        };
    }

    public static EffectivePerformanceSettings Resolve(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string mode = NormalizeMode(settings.PerformanceMode);
        if (mode == ModeCustom) return ResolveCustom(settings);
        return ResolvePreset(mode) with
        {
            AllowTextMarqueeAnimations = settings.EnableTextMarqueeAnimations,
            AllowVinylRotationAnimations = settings.EnableVinylRotationAnimations,
            AllowGlanceImageAutoRotation = settings.EnableGlanceImageAutoRotation,
            AllowCompactAmbientAnimations = settings.EnableCompactAmbientAnimations
        };
    }

    public static bool Normalize(AppSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        string mode = NormalizeMode(settings.PerformanceMode);
        int hiddenDelay = NormalizeHiddenCacheCleanupDelaySeconds(
            settings.HiddenCacheCleanupDelaySeconds);
        int visibleIdleDelay = NormalizeVisibleIdleCacheCleanupDelaySeconds(
            settings.VisibleIdleCacheCleanupDelaySeconds);
        int transientWindowDelay = NormalizeTransientWindowReleaseDelaySeconds(
            settings.TransientWindowReleaseDelaySeconds);
        string cacheBudget = NormalizeCacheBudget(settings.PerformanceCacheBudget);
        string hiddenCleanupScope = NormalizeHiddenCacheCleanupScope(
            settings.HiddenCacheCleanupScope);
        bool allowTextMarqueeAnimations =
            settings.EnableTextMarqueeAnimations;
        bool allowVinylRotationAnimations =
            settings.EnableVinylRotationAnimations;
        bool allowGlanceImageAutoRotation =
            settings.EnableGlanceImageAutoRotation;
        bool allowCompactAmbientAnimations =
            settings.EnableCompactAmbientAnimations;
        bool keepCapsuleWarm = settings.Performance.KeepCapsuleContentWarm;

        if (!string.Equals(mode, ModeCustom, StringComparison.Ordinal))
        {
            EffectivePerformanceSettings preset = ResolvePreset(mode);
            hiddenDelay = preset.HiddenCacheCleanupDelaySeconds;
            visibleIdleDelay = preset.VisibleIdleCacheCleanupDelaySeconds;
            transientWindowDelay = preset.TransientWindowReleaseDelaySeconds;
            cacheBudget = preset.CacheBudget;
            hiddenCleanupScope = preset.HiddenCacheCleanupScope;
            keepCapsuleWarm = preset.KeepCapsuleContentWarm;
        }

        bool changed = false;
        changed |= SetIfChanged(settings.PerformanceMode, mode, value =>
            settings.PerformanceMode = value);
        changed |= SetIfChanged(
            settings.HiddenCacheCleanupDelaySeconds,
            hiddenDelay,
            value => settings.HiddenCacheCleanupDelaySeconds = value);
        changed |= SetIfChanged(
            settings.VisibleIdleCacheCleanupDelaySeconds,
            visibleIdleDelay,
            value => settings.VisibleIdleCacheCleanupDelaySeconds = value);
        changed |= SetIfChanged(
            settings.TransientWindowReleaseDelaySeconds,
            transientWindowDelay,
            value => settings.TransientWindowReleaseDelaySeconds = value);
        changed |= SetIfChanged(
            settings.Performance.IdleWorkingSetTrimDelaySeconds,
            NormalizeIdleWorkingSetTrimDelaySeconds(settings.Performance.IdleWorkingSetTrimDelaySeconds),
            value => settings.Performance.IdleWorkingSetTrimDelaySeconds = value);
        changed |= SetIfChanged(
            settings.PerformanceCacheBudget,
            cacheBudget,
            value => settings.PerformanceCacheBudget = value);
        changed |= SetIfChanged(
            settings.HiddenCacheCleanupScope,
            hiddenCleanupScope,
            value => settings.HiddenCacheCleanupScope = value);
        changed |= SetIfChanged(
            settings.Performance.KeepCapsuleContentWarm,
            keepCapsuleWarm,
            value => settings.Performance.KeepCapsuleContentWarm = value);
        changed |= SetIfChanged(
            settings.EnableTextMarqueeAnimations,
            allowTextMarqueeAnimations,
            value => settings.EnableTextMarqueeAnimations = value);
        changed |= SetIfChanged(
            settings.EnableVinylRotationAnimations,
            allowVinylRotationAnimations,
            value => settings.EnableVinylRotationAnimations = value);
        changed |= SetIfChanged(
            settings.EnableGlanceImageAutoRotation,
            allowGlanceImageAutoRotation,
            value => settings.EnableGlanceImageAutoRotation = value);
        changed |= SetIfChanged(
            settings.EnableCompactAmbientAnimations,
            allowCompactAmbientAnimations,
            value => settings.EnableCompactAmbientAnimations = value);
        bool legacyDecorativeAnimationsEnabled =
            allowTextMarqueeAnimations &&
            allowVinylRotationAnimations &&
            allowGlanceImageAutoRotation &&
            allowCompactAmbientAnimations;
        changed |= SetIfChanged(
            settings.EnableContinuousDecorativeAnimations,
            legacyDecorativeAnimationsEnabled,
            value => settings.EnableContinuousDecorativeAnimations = value);
        return changed;
    }

    public static void ApplyPreset(AppSettings settings, string? mode)
    {
        ArgumentNullException.ThrowIfNull(settings);

        settings.PerformanceMode = NormalizeMode(mode);
        if (string.Equals(
                settings.PerformanceMode,
                ModeCustom,
                StringComparison.Ordinal))
        {
            settings.HiddenCacheCleanupDelaySeconds =
                NormalizeHiddenCacheCleanupDelaySeconds(
                    settings.HiddenCacheCleanupDelaySeconds);
            settings.VisibleIdleCacheCleanupDelaySeconds =
                NormalizeVisibleIdleCacheCleanupDelaySeconds(
                    settings.VisibleIdleCacheCleanupDelaySeconds);
            settings.TransientWindowReleaseDelaySeconds =
                NormalizeTransientWindowReleaseDelaySeconds(
                    settings.TransientWindowReleaseDelaySeconds);
            settings.PerformanceCacheBudget =
                NormalizeCacheBudget(settings.PerformanceCacheBudget);
            settings.HiddenCacheCleanupScope =
                NormalizeHiddenCacheCleanupScope(
                    settings.HiddenCacheCleanupScope);
            settings.EnableContinuousDecorativeAnimations =
                settings.EnableTextMarqueeAnimations &&
                settings.EnableVinylRotationAnimations &&
                settings.EnableGlanceImageAutoRotation &&
                settings.EnableCompactAmbientAnimations;
            return;
        }

        EffectivePerformanceSettings preset = ResolvePreset(
            settings.PerformanceMode);
        settings.HiddenCacheCleanupDelaySeconds =
            preset.HiddenCacheCleanupDelaySeconds;
        settings.VisibleIdleCacheCleanupDelaySeconds =
            preset.VisibleIdleCacheCleanupDelaySeconds;
        settings.TransientWindowReleaseDelaySeconds =
            preset.TransientWindowReleaseDelaySeconds;
        settings.PerformanceCacheBudget = preset.CacheBudget;
        settings.HiddenCacheCleanupScope = preset.HiddenCacheCleanupScope;
        settings.Performance.KeepCapsuleContentWarm = preset.KeepCapsuleContentWarm;
        settings.EnableContinuousDecorativeAnimations =
            settings.EnableTextMarqueeAnimations &&
            settings.EnableVinylRotationAnimations &&
            settings.EnableGlanceImageAutoRotation &&
            settings.EnableCompactAmbientAnimations;
    }

    private static EffectivePerformanceSettings ResolvePreset(string mode) =>
        NormalizeMode(mode) switch
        {
            ModeResourceSaver => s_resourceSaverPreset,
            ModeResponsive => s_responsivePreset,
            _ => s_balancedPreset
        };

    private static EffectivePerformanceSettings ResolveCustom(
        AppSettings settings)
    {
        int hiddenDelay = NormalizeHiddenCacheCleanupDelaySeconds(
            settings.HiddenCacheCleanupDelaySeconds);
        int deepDelay = hiddenDelay switch
        {
            CleanupAfter5Minutes => CleanupAfter10Minutes,
            _ => CleanupAfter5Minutes
        };
        string cacheBudget = NormalizeCacheBudget(
            settings.PerformanceCacheBudget);
        return new(
            ModeCustom,
            hiddenDelay,
            deepDelay,
            settings.EnableTextMarqueeAnimations,
            settings.EnableVinylRotationAnimations,
            settings.EnableGlanceImageAutoRotation,
            settings.EnableCompactAmbientAnimations,
            NormalizeVisibleIdleCacheCleanupDelaySeconds(
                settings.VisibleIdleCacheCleanupDelaySeconds),
            NormalizeTransientWindowReleaseDelaySeconds(
                settings.TransientWindowReleaseDelaySeconds),
            cacheBudget,
            NormalizeHiddenCacheCleanupScope(
                settings.HiddenCacheCleanupScope),
            settings.Performance.KeepCapsuleContentWarm);
    }

    private static bool SetIfChanged<T>(
        T current,
        T value,
        Action<T> setter)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            return false;
        }

        setter(value);
        return true;
    }
}
