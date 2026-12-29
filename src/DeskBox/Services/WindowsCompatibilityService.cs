using System.Diagnostics;
using DeskBox.Helpers;
using DeskBox.Platform;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace DeskBox.Services;

/// <summary>
/// Centralizes OS and user visual capability checks.  The project is compiled
/// against a current Windows SDK, so every Win11-only call must still be
/// guarded at runtime for the Win10 compatibility floor.
/// </summary>
public static class WindowsCompatibilityService
{
    public const int Windows11Build = 22000;
    public const double MinSystemTextScaleFactor = 1.0;
    public const double MaxSystemTextScaleFactor = 2.25;

    /// <summary>
    /// Workaround for microsoft-ui-xaml#12210: a window destroyed while
    /// <c>ExtendsContentIntoTitleBar</c> is still set leaks ~35 handles and
    /// 2-3 MB of native memory per open/close cycle. Call from every Closed
    /// handler of a window that opted into the extended title bar.
    /// </summary>
    public static void ReleaseTitleBarExtensions(Window window, AppWindow? appWindow)
    {
        try
        {
            window.SetTitleBar(null);
            window.ExtendsContentIntoTitleBar = false;
            if (appWindow is not null && AppWindowTitleBar.IsCustomizationSupported())
            {
                appWindow.TitleBar.ResetToDefault();
            }
        }
        catch (Exception ex)
        {
            App.Log($"[WindowsCompatibilityService] Title bar release failed: {ex.Message}");
        }
    }

    private static readonly Lazy<int> s_osBuild = new(GetOsBuild);
    private static readonly object s_animationSettingsCacheGate = new();
    private static readonly long s_animationSettingsCacheDurationTicks =
        Stopwatch.Frequency * 2;
    private static long s_animationSettingsReadTimestamp;
    private static int s_cachedShouldAnimate = -1;

    // WinRT settings objects are process-wide singletons by design; allocating
    // them per read creates a fresh RCW every call on hot paths (stack
    // animations, compact borders, navigation checks). Cache one instance and
    // subscribe to change events to invalidate the composite animation cache
    // immediately instead of waiting for the TTL.
    private static readonly object s_settingsInstanceGate = new();
    private static UISettings? s_uiSettings;
    private static AccessibilitySettings? s_accessibilitySettings;

    /// <summary>
    /// Raised when Windows' accessibility text-size setting changes. The
    /// callback can arrive off the UI thread; visual consumers must marshal
    /// back to their dispatcher before changing layout state.
    /// </summary>
    public static event Action? TextScaleFactorChanged;

    /// <summary>
    /// Raised when the system transparency-effects switch flips. Only
    /// available on Win11 22H2+ (UniversalApiContract 14); on older builds
    /// the event contract is absent and this never fires. The callback can
    /// arrive off the UI thread — marshal before touching UI.
    /// </summary>
    public static event Action? AdvancedEffectsEnabledChanged;

    /// <summary>
    /// Raised when Windows High Contrast mode is toggled on or off. Callbacks
    /// may arrive off the UI thread; visual consumers must marshal back to
    /// their window's dispatcher before mutating XAML or backdrop state.
    /// </summary>
    public static event Action? HighContrastChanged;

    public static int OsBuild => s_osBuild.Value;

    public static bool IsWindows11OrLater => OsBuild >= Windows11Build;

    public static bool SupportsWin11DwmAttributes => IsWindows11OrLater;

    public static bool SupportsNativeWindowCorners => IsWindows11OrLater;

    public static bool SupportsWidgetCorners => true;

    public static bool SupportsMica => IsWindows11OrLater && IsSupported(() => MicaController.IsSupported());

    public static bool SupportsDesktopAcrylic =>
        IsSupported(() => DesktopAcrylicController.IsSupported());

    public static bool UsesLegacyWindowAcrylic => !IsWindows11OrLater;

    public static bool IsSoftwareOrRemoteGraphicsSession =>
        Win32Helper.GetSystemMetrics(Win32Helper.SM_REMOTESESSION) != 0 ||
        CustomWidgetNativeMetrics.IsPrimaryAdapterSoftwareOrSynthetic();

    public static string ResolveWidgetMaterialType(string? requestedMaterialType)
    {
        return ResolveWidgetMaterialTypeForBuild(requestedMaterialType, OsBuild);
    }

    /// <summary>
    /// Resolves the corner preference rendered by widget and popup XAML/backdrop
    /// surfaces on the current platform (supported on Windows 10 19041+ and Windows 11).
    /// </summary>
    public static string ResolveEffectiveWidgetCornerPreference(string? requestedPreference)
    {
        return ResolveEffectiveWidgetCornerPreferenceForBuild(requestedPreference, OsBuild);
    }

    internal static string ResolveEffectiveWidgetCornerPreferenceForBuild(
        string? requestedPreference,
        int osBuild)
    {
        _ = osBuild;
        return requestedPreference is
            SettingsService.WidgetCornerPreferenceSquare or
            SettingsService.WidgetCornerPreferenceSmall or
            SettingsService.WidgetCornerPreferenceRound or
            SettingsService.WidgetCornerPreferenceLarge
                ? requestedPreference
                : SettingsService.WidgetCornerPreferenceRound;
    }

    /// <summary>
    /// Resolves the compact media corner mode rendered on the current platform
    /// (supported on Windows 10 19041+ and Windows 11).
    /// </summary>
    public static string ResolveEffectiveWidgetCompactMediaCornerMode(string? requestedMode)
    {
        return ResolveEffectiveWidgetCompactMediaCornerModeForBuild(requestedMode, OsBuild);
    }

    internal static string ResolveEffectiveWidgetCompactMediaCornerModeForBuild(
        string? requestedMode,
        int osBuild)
    {
        _ = osBuild;
        return SettingsService.NormalizeWidgetCompactMediaCornerMode(requestedMode);
    }

    internal static string ResolveWidgetMaterialTypeForBuild(
        string? requestedMaterialType,
        int osBuild)
    {
        string normalized = requestedMaterialType is
            SettingsService.WidgetMaterialTypeMica or
            SettingsService.WidgetMaterialTypeMicaAlt or
            SettingsService.WidgetMaterialTypeAcrylic or
            SettingsService.WidgetMaterialTypeAcrylicBase or
            SettingsService.WidgetMaterialTypeLiquidGlass or
            SettingsService.WidgetMaterialTypeSolid
                ? requestedMaterialType
                : SettingsService.WidgetMaterialTypeAcrylic;

        if (osBuild < Windows11Build &&
            (SettingsService.IsMicaMaterial(normalized) || normalized == SettingsService.WidgetMaterialTypeLiquidGlass))
        {
            return SettingsService.WidgetMaterialTypeAcrylic;
        }

        return normalized;
    }

    /// <summary>
    /// Applies a secondary-window backdrop without invoking Win11-only APIs on
    /// the Windows 10 compatibility floor. If no system material is available,
    /// SystemBackdrop is cleared and the window's opaque XAML surface remains
    /// the solid-color fallback.
    /// </summary>
    public static string ApplySafeBackdrop(Window window, bool preferMica = true)
    {
        ArgumentNullException.ThrowIfNull(window);
        string kind = ResolveSafeBackdropKind(
            preferMica,
            SupportsMica,
            SupportsDesktopAcrylic,
            IsHighContrast);
        try
        {
            switch (kind)
            {
                case "Mica":
                    window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.BaseAlt };
                    return "Mica";
                case "Acrylic":
                    window.SystemBackdrop = new DesktopAcrylicBackdrop();
                    return "Acrylic";
            }
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Backdrop] System material unavailable: {ex.Message}");
        }

        window.SystemBackdrop = null;
        ApplySolidRootSurfaceFallback(window);
        return "Solid";
    }

    /// <summary>
    /// Applies the unified settings-shell backdrop: standard <see cref="MicaKind.Base"/>
    /// on Windows 11 (matching Windows Settings so cards sit directly on the base
    /// Mica canvas without a secondary content layer), falling back directly to the
    /// themed solid surface (<c>#F3F3F3</c>/<c>#202020</c> or system contrast color)
    /// when Mica is unavailable (Windows 10) or high contrast is active.
    /// </summary>
    public static string ApplySettingsBackdrop(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        string kind = ResolveSettingsBackdropKind(SupportsMica, IsHighContrast);
        if (kind == "Mica")
        {
            try
            {
                if (window.SystemBackdrop is not MicaBackdrop)
                {
                    window.SystemBackdrop = new MicaBackdrop { Kind = MicaKind.Base };
                }

                if (window.Content is Panel micaRoot)
                {
                    micaRoot.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
                }

                return "Mica";
            }
            catch (Exception ex)
            {
                App.LogVerbose($"[Backdrop] Settings Mica unavailable: {ex.Message}");
            }
        }

        window.SystemBackdrop = null;
        if (window.Content is Panel rootPanel)
        {
            rootPanel.Background = CreateSolidThemeBackgroundBrush(rootPanel);
        }

        return "Solid";
    }

    internal static string ResolveSettingsBackdropKind(
        bool supportsMica,
        bool isHighContrast) =>
        supportsMica && !isHighContrast ? "Mica" : "Solid";

    private static void ApplySolidRootSurfaceFallback(Window window)
    {
        try
        {
            if (window.Content is not Panel rootPanel)
            {
                return;
            }

            bool needsFallback = rootPanel.Background is null ||
                (rootPanel.Background is SolidColorBrush solid && solid.Color.A == 0);
            if (!needsFallback)
            {
                return;
            }

            rootPanel.Background = CreateSolidThemeBackgroundBrush(rootPanel);
            Windows.Foundation.TypedEventHandler<FrameworkElement, object> themeChangedHandler = static (sender, _) =>
            {
                if (sender is Panel panel)
                {
                    panel.Background = CreateSolidThemeBackgroundBrush(panel);
                }
            };
            rootPanel.ActualThemeChanged += themeChangedHandler;

            Windows.Foundation.TypedEventHandler<object, WindowEventArgs>? closedHandler = null;
            closedHandler = (sender, _) =>
            {
                rootPanel.ActualThemeChanged -= themeChangedHandler;
                if (sender is Window closingWindow && closedHandler is not null)
                {
                    closingWindow.Closed -= closedHandler;
                }
            };
            window.Closed += closedHandler;
        }
        catch (Exception ex)
        {
            App.LogVerbose($"[Backdrop] Solid fallback brush apply skipped: {ex.Message}");
        }
    }

    internal static Windows.UI.Color ResolveSolidSettingsFallbackColor(
        bool isDark,
        bool isHighContrast) =>
        isHighContrast
            ? ResolveHighContrastBackgroundColor(isDark)
            : isDark
                ? Windows.UI.Color.FromArgb(255, 32, 32, 32)
                : Windows.UI.Color.FromArgb(255, 243, 243, 243);

    private static SolidColorBrush CreateSolidThemeBackgroundBrush(Panel rootPanel)
    {
        bool isDark = NeutralInteractionBrush.IsDarkTheme(rootPanel);
        return new SolidColorBrush(ResolveSolidSettingsFallbackColor(isDark, IsHighContrast));
    }

    /// <summary>
    /// The capability chain of <see cref="ApplySafeBackdrop"/> as a pure
    /// function: Mica when preferred and supported, else desktop acrylic,
    /// else the opaque XAML fallback. Controller-creation failures inside
    /// ApplySafeBackdrop degrade through the same endpoint ("Solid").
    /// </summary>
    internal static string ResolveSafeBackdropKind(
        bool preferMica,
        bool supportsMica,
        bool supportsDesktopAcrylic,
        bool isHighContrast = false)
    {
        if (isHighContrast)
        {
            return "Solid";
        }

        if (preferMica && supportsMica)
        {
            return "Mica";
        }

        return supportsDesktopAcrylic ? "Acrylic" : "Solid";
    }

    public static bool AreAnimationsEnabled => ReadUiSetting(
        static settings => settings.AnimationsEnabled,
        fallback: true);

    /// <summary>
    /// Returns Windows' text-only accessibility scale. Display DPI is already
    /// handled by WinUI and is deliberately not folded into this value.
    /// </summary>
    public static double ResolveSystemTextScaleFactor()
    {
        UISettings? settings = UiSettingsInstance;
        if (settings is null)
        {
            return MinSystemTextScaleFactor;
        }

        try
        {
            return NormalizeSystemTextScaleFactor(settings.TextScaleFactor);
        }
        catch
        {
            return MinSystemTextScaleFactor;
        }
    }

    internal static double NormalizeSystemTextScaleFactor(double value) =>
        double.IsFinite(value)
            ? Math.Clamp(
                value,
                MinSystemTextScaleFactor,
                MaxSystemTextScaleFactor)
            : MinSystemTextScaleFactor;

    /// <summary>
    /// Reads the system transparency-effects switch. The property ships in
    /// UniversalApiContract v10, which the Windows 10 19041 floor covers, so
    /// it is referenced directly — the previous reflection lookup kept the
    /// getter out of Native AOT retail builds and silently degraded to
    /// "always enabled". The changed-event below stays ApiInformation-guarded
    /// because its contract is newer than the floor.
    /// </summary>
    public static bool AreAdvancedEffectsEnabled =>
        UiSettingsInstance?.AdvancedEffectsEnabled ?? true;

    public static bool IsHighContrast => ReadAccessibilitySetting(
        static settings => settings.HighContrast,
        fallback: false);

    /// <summary>
    /// Reads a system UI color from the shared <see cref="UISettings"/>
    /// instance. Returns null when the settings object is unavailable so
    /// callers can keep their configured fallback.
    /// </summary>
    public static Windows.UI.Color? TryGetUiColor(
        Windows.UI.ViewManagement.UIColorType colorType)
    {
        UISettings? settings = UiSettingsInstance;
        if (settings is null)
        {
            return null;
        }

        try
        {
            return settings.GetColorValue(colorType);
        }
        catch
        {
            return null;
        }
    }

    public static Windows.UI.Color ResolveHighContrastBackgroundColor(bool isDark) =>
        TryGetUiColor(Windows.UI.ViewManagement.UIColorType.Background)
        ?? (isDark
            ? Windows.UI.Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
            : Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));

    public static Windows.UI.Color ResolveHighContrastForegroundColor(bool isDark) =>
        TryGetUiColor(Windows.UI.ViewManagement.UIColorType.Foreground)
        ?? (isDark
            ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
            : Windows.UI.Color.FromArgb(0xFF, 0x00, 0x00, 0x00));

    public static bool ShouldAnimate
    {
        get
        {
            long now = Stopwatch.GetTimestamp();
            int cached = Volatile.Read(ref s_cachedShouldAnimate);
            long readAt = Volatile.Read(ref s_animationSettingsReadTimestamp);
            if (cached >= 0 &&
                now - readAt <= s_animationSettingsCacheDurationTicks)
            {
                return cached == 1;
            }

            lock (s_animationSettingsCacheGate)
            {
                now = Stopwatch.GetTimestamp();
                cached = Volatile.Read(ref s_cachedShouldAnimate);
                readAt = Volatile.Read(ref s_animationSettingsReadTimestamp);
                if (cached >= 0 &&
                    now - readAt <= s_animationSettingsCacheDurationTicks)
                {
                    return cached == 1;
                }

                bool shouldAnimate = ResolveShouldAnimate(
                    AreAnimationsEnabled,
                    AreAdvancedEffectsEnabled,
                    IsHighContrast);
                Volatile.Write(
                    ref s_cachedShouldAnimate,
                    shouldAnimate ? 1 : 0);
                Volatile.Write(
                    ref s_animationSettingsReadTimestamp,
                    now);
                return shouldAnimate;
            }
        }
    }

    internal static bool ResolveShouldAnimate(
        bool animationsEnabled,
        bool advancedEffectsEnabled,
        bool highContrast)
    {
        return animationsEnabled && advancedEffectsEnabled && !highContrast;
    }

    public static bool ShouldAnimateContinuousMedia =>
        ResolveShouldAnimateContinuousMedia(AreAnimationsEnabled, IsHighContrast);

    internal static bool ResolveShouldAnimateContinuousMedia(
        bool animationsEnabled,
        bool highContrast)
    {
        return animationsEnabled && !highContrast;
    }

    private static int GetOsBuild()
    {
        try
        {
            return Environment.OSVersion.Version.Build;
        }
        catch
        {
            // Capability detection must fail closed. Assuming Windows 11 here
            // could invoke unsupported DWM/backdrop APIs on the Win10 floor.
            return 0;
        }
    }

    private static bool IsSupported(Func<bool> probe)
    {
        try
        {
            return probe();
        }
        catch
        {
            return false;
        }
    }

    private static UISettings? UiSettingsInstance
    {
        get
        {
            if (s_uiSettings is not null)
            {
                return s_uiSettings;
            }

            lock (s_settingsInstanceGate)
            {
                if (s_uiSettings is not null)
                {
                    return s_uiSettings;
                }

                try
                {
                    var settings = new UISettings();
                    settings.AnimationsEnabledChanged +=
                        UiSettings_Changed;
                    settings.TextScaleFactorChanged +=
                        UiSettings_TextScaleFactorChanged;
                    if (Windows.Foundation.Metadata.ApiInformation.IsEventPresent(
                            "Windows.UI.ViewManagement.UISettings",
                            "AdvancedEffectsEnabledChanged"))
                    {
                        settings.AdvancedEffectsEnabledChanged +=
                            UiSettings_AdvancedEffectsEnabledChanged;
                    }
                    s_uiSettings = settings;
                }
                catch
                {
                    // Leave null; the fallback values apply and the next
                    // probe retries creation.
                }

                return s_uiSettings;
            }
        }
    }

    private static AccessibilitySettings? AccessibilitySettingsInstance
    {
        get
        {
            if (s_accessibilitySettings is not null)
            {
                return s_accessibilitySettings;
            }

            lock (s_settingsInstanceGate)
            {
                if (s_accessibilitySettings is not null)
                {
                    return s_accessibilitySettings;
                }

                try
                {
                    var settings = new AccessibilitySettings();
                    settings.HighContrastChanged +=
                        AccessibilitySettings_Changed;
                    s_accessibilitySettings = settings;
                }
                catch
                {
                    // Leave null; the fallback value applies.
                }

                return s_accessibilitySettings;
            }
        }
    }

    private static void UiSettings_Changed(UISettings sender, object args) =>
        InvalidateAnimationCapabilityCache();

    private static void UiSettings_TextScaleFactorChanged(
        UISettings sender,
        object args) =>
        TextScaleFactorChanged?.Invoke();

    private static void UiSettings_AdvancedEffectsEnabledChanged(
        UISettings sender,
        object args) =>
        AdvancedEffectsEnabledChanged?.Invoke();

    private static void AccessibilitySettings_Changed(
        AccessibilitySettings sender,
        object args)
    {
        InvalidateAnimationCapabilityCache();
        HighContrastChanged?.Invoke();
    }

    private static void InvalidateAnimationCapabilityCache() =>
        Volatile.Write(ref s_cachedShouldAnimate, -1);

    private static bool ReadUiSetting(Func<UISettings, bool> read, bool fallback)
    {
        UISettings? settings = UiSettingsInstance;
        if (settings is null)
        {
            return fallback;
        }

        try
        {
            return read(settings);
        }
        catch
        {
            return fallback;
        }
    }

    private static bool ReadAccessibilitySetting(
        Func<AccessibilitySettings, bool> read,
        bool fallback)
    {
        AccessibilitySettings? settings = AccessibilitySettingsInstance;
        if (settings is null)
        {
            return fallback;
        }

        try
        {
            return read(settings);
        }
        catch
        {
            return fallback;
        }
    }
}
