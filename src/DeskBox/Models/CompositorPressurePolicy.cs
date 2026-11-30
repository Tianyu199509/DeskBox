using DeskBox.Contracts;

namespace DeskBox.Models;

public readonly record struct CompositorPressureInput(
    string? PerformanceMode,
    string? MaterialType,
    string? BackgroundMode,
    int VisibleIndependentWindowCount,
    int VisibleAcrylicWindowCount,
    int MaxDisplayRefreshRateHz,
    bool IsDeskBoxForeground,
    bool SupportsMica);

public readonly record struct CompositorPressureEvaluation(
    bool IsHighCompositorPressure,
    bool ShouldParkUnfocusedDecorativeAnimations,
    bool ShouldShowMultiWindowAcrylicAdvisory,
    bool RecommendMicaAlternative,
    int VisibleIndependentWindowCount,
    int VisibleAcrylicWindowCount,
    int MaxDisplayRefreshRateHz);

/// <summary>
/// Pure policy for DWM multi-window composition pressure and material guidance.
/// Evaluates when <c>ResourceSaver</c> should gracefully park continuous
/// decorative animations on non-hovered widgets after a 3-second grace period,
/// keeping light desktops and <c>Balanced</c> mode continuously animated.
/// </summary>
public static class CompositorPressurePolicy
{
    public const int HighPressureAcrylicWindowThreshold = 6;
    public const int HighPressureTotalWindowThreshold = 12;
    public const int HighRefreshRateThresholdHz = 100;
    public const int MultiWindowAcrylicAdvisoryThreshold = 8;
    public const int IdleHoverParkDelayMilliseconds = 3000;

    private const string ModeResourceSaver = "ResourceSaver";

    public static bool IsRealTimeAcrylicActive(
        string? materialType,
        string? backgroundMode,
        bool supportsMica)
    {
        if (WidgetBackgroundModeKinds.Normalize(backgroundMode) !=
            WidgetBackgroundModeKinds.Material)
        {
            return false;
        }

        if (string.Equals(materialType, WidgetMaterialKinds.Acrylic, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(materialType, WidgetMaterialKinds.AcrylicBase, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // On Windows 10 (SupportsMica == false), persisted Mica / MicaAlt resolves
        // to real-time window Acrylic at runtime.
        return !supportsMica &&
            (string.Equals(materialType, WidgetMaterialKinds.Mica, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(materialType, WidgetMaterialKinds.MicaAlt, StringComparison.OrdinalIgnoreCase));
    }

    public static bool ShouldShowMultiWindowAcrylicAdvisory(
        string? materialType,
        string? backgroundMode,
        int visibleIndependentWindowCount,
        bool supportsMica) =>
        visibleIndependentWindowCount >= MultiWindowAcrylicAdvisoryThreshold &&
        IsRealTimeAcrylicActive(materialType, backgroundMode, supportsMica);

    public static CompositorPressureEvaluation Evaluate(CompositorPressureInput input)
    {
        int visibleWindows = Math.Max(0, input.VisibleIndependentWindowCount);
        int acrylicWindows = Math.Clamp(input.VisibleAcrylicWindowCount, 0, visibleWindows);
        int refreshHz = input.MaxDisplayRefreshRateHz > 0 ? input.MaxDisplayRefreshRateHz : 60;

        bool isResourceSaver = string.Equals(
            input.PerformanceMode?.Trim(),
            ModeResourceSaver,
            StringComparison.OrdinalIgnoreCase);

        bool isHighPressure = isResourceSaver &&
            (acrylicWindows >= HighPressureAcrylicWindowThreshold ||
             (visibleWindows >= HighPressureTotalWindowThreshold &&
              refreshHz >= HighRefreshRateThresholdHz));

        bool shouldParkUnfocused = isHighPressure && !input.IsDeskBoxForeground;
        bool shouldShowAdvisory = ShouldShowMultiWindowAcrylicAdvisory(
            input.MaterialType,
            input.BackgroundMode,
            visibleWindows,
            input.SupportsMica);

        return new CompositorPressureEvaluation(
            IsHighCompositorPressure: isHighPressure,
            ShouldParkUnfocusedDecorativeAnimations: shouldParkUnfocused,
            ShouldShowMultiWindowAcrylicAdvisory: shouldShowAdvisory,
            RecommendMicaAlternative: input.SupportsMica,
            VisibleIndependentWindowCount: visibleWindows,
            VisibleAcrylicWindowCount: acrylicWindows,
            MaxDisplayRefreshRateHz: refreshHz);
    }
}
