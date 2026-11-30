using DeskBox.Models;
using Windows.UI;

namespace DeskBox.Services;

internal enum GlanceTextPolarity
{
    LightText,
    DarkText
}

internal readonly record struct GlanceNormalizedRect(
    double Left,
    double Top,
    double Right,
    double Bottom);

internal readonly record struct GlanceWeightedRegion(
    GlanceNormalizedRect Rect,
    double Weight);

internal readonly record struct GlanceResolvedTextAppearance(
    bool UseOverride,
    GlanceTextPolarity Polarity,
    Color PrimaryColor,
    Color SecondaryColor,
    bool UseLightScrim);

/// <summary>
/// Resolves Glance foreground text colors and readability scrim polarity from
/// the active text-color mode, layout ROI, image fit/focus, background image
/// transparency, and cached 8x8 luminance grid.
/// </summary>
internal static class GlanceAdaptiveTextColorPolicy
{
    public static readonly Color LightPrimaryTextColor = Color.FromArgb(0xFF, 0xF7, 0xF7, 0xF7);
    public static readonly Color LightSecondaryTextColor = Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF);
    public static readonly Color DarkPrimaryTextColor = Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
    public static readonly Color DarkSecondaryTextColor = Color.FromArgb(0xCC, 0x1A, 0x1A, 0x1A);

    private const double DarkHostBackdropLuminance = 0.04;
    private const double LightHostBackdropLuminance = 0.88;
    private const double EnterDarkTextLuminance = 0.36;
    private const double KeepDarkTextLuminance = 0.31;
    private const double EnterDarkTextBrightRatio = 0.48;
    private const double KeepDarkTextBrightRatio = 0.42;

    private static readonly GlanceWeightedRegion[] PhotoCenterRegions =
    [
        new(new GlanceNormalizedRect(0.18, 0.24, 0.82, 0.76), 1.0)
    ];

    private static readonly GlanceWeightedRegion[] PhotoBottomLeftRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.52, 0.68, 1.0), 1.0)
    ];

    private static readonly GlanceWeightedRegion[] EditorialRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.0, 0.65, 0.36), 0.45),
        new(new GlanceNormalizedRect(0.0, 0.62, 1.0, 1.0), 0.55)
    ];

    private static readonly GlanceWeightedRegion[] TodayCardRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.08, 0.82, 0.88), 1.0)
    ];

    private static readonly GlanceWeightedRegion[] WeekStripRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.0, 1.0, 0.36), 0.75),
        new(new GlanceNormalizedRect(0.0, 0.78, 1.0, 1.0), 0.25)
    ];

    private static readonly GlanceWeightedRegion[] ExpandedMonthCalendarRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.0, 0.72, 0.32), 1.0)
    ];

    private static readonly GlanceWeightedRegion[] FullSurfaceRegions =
    [
        new(new GlanceNormalizedRect(0.0, 0.0, 1.0, 1.0), 1.0)
    ];

    public static IReadOnlyList<GlanceWeightedRegion> ResolveTextRegions(
        GlanceStyle effectiveStyle,
        GlancePhotoClockAlignment alignment,
        bool isCompactCalendar)
    {
        return effectiveStyle switch
        {
            GlanceStyle.PhotoClock when alignment == GlancePhotoClockAlignment.BottomLeft =>
                PhotoBottomLeftRegions,
            GlanceStyle.PhotoClock => PhotoCenterRegions,
            GlanceStyle.Editorial => EditorialRegions,
            GlanceStyle.TodayCard => TodayCardRegions,
            GlanceStyle.WeekStrip => WeekStripRegions,
            GlanceStyle.MonthCalendar => isCompactCalendar
                ? FullSurfaceRegions
                : ExpandedMonthCalendarRegions,
            _ => PhotoCenterRegions
        };
    }

    public static GlanceNormalizedRect MapViewportRegionToImageUv(
        GlanceNormalizedRect viewportRect,
        double viewportWidth,
        double viewportHeight,
        int sourceWidth,
        int sourceHeight,
        GlanceImageFitMode fit,
        GlanceImageFocus focus)
    {
        double left = Math.Clamp(viewportRect.Left, 0.0, 1.0);
        double top = Math.Clamp(viewportRect.Top, 0.0, 1.0);
        double right = Math.Clamp(viewportRect.Right, left, 1.0);
        double bottom = Math.Clamp(viewportRect.Bottom, top, 1.0);

        if (viewportWidth <= 0 ||
            viewportHeight <= 0 ||
            sourceWidth <= 0 ||
            sourceHeight <= 0)
        {
            return new GlanceNormalizedRect(left, top, right, bottom);
        }

        double viewportAspect = viewportWidth / viewportHeight;
        double sourceAspect = (double)sourceWidth / sourceHeight;
        if (!double.IsFinite(viewportAspect) ||
            !double.IsFinite(sourceAspect) ||
            Math.Abs(viewportAspect - sourceAspect) < 0.001)
        {
            return new GlanceNormalizedRect(left, top, right, bottom);
        }

        double horizontalAlign = focus switch
        {
            GlanceImageFocus.Left => 0.0,
            GlanceImageFocus.Right => 1.0,
            _ => 0.5
        };
        double verticalAlign = focus switch
        {
            GlanceImageFocus.Top => 0.0,
            GlanceImageFocus.Bottom => 1.0,
            _ => 0.5
        };

        if (fit == GlanceImageFitMode.Fill)
        {
            if (sourceAspect > viewportAspect)
            {
                // Wider photo cropped horizontally to fill viewport.
                double visibleWidthFraction = viewportAspect / sourceAspect;
                double offsetU = (1.0 - visibleWidthFraction) * horizontalAlign;
                return new GlanceNormalizedRect(
                    Math.Clamp(offsetU + (left * visibleWidthFraction), 0.0, 1.0),
                    top,
                    Math.Clamp(offsetU + (right * visibleWidthFraction), 0.0, 1.0),
                    bottom);
            }

            // Taller photo cropped vertically to fill viewport.
            double visibleHeightFraction = sourceAspect / viewportAspect;
            double offsetV = (1.0 - visibleHeightFraction) * verticalAlign;
            return new GlanceNormalizedRect(
                left,
                Math.Clamp(offsetV + (top * visibleHeightFraction), 0.0, 1.0),
                right,
                Math.Clamp(offsetV + (bottom * visibleHeightFraction), 0.0, 1.0));
        }

        // GlanceImageFitMode.Fit (Uniform): letterboxed inside the viewport.
        if (sourceAspect > viewportAspect)
        {
            double occupiedHeightFraction = viewportAspect / sourceAspect;
            double topOffset = (1.0 - occupiedHeightFraction) * verticalAlign;
            double mappedTop = Math.Clamp((top - topOffset) / occupiedHeightFraction, 0.0, 1.0);
            double mappedBottom = Math.Clamp((bottom - topOffset) / occupiedHeightFraction, 0.0, 1.0);
            if (mappedBottom <= mappedTop)
            {
                return new GlanceNormalizedRect(left, 0.0, right, 1.0);
            }

            return new GlanceNormalizedRect(left, mappedTop, right, mappedBottom);
        }

        double occupiedWidthFraction = sourceAspect / viewportAspect;
        double leftOffset = (1.0 - occupiedWidthFraction) * horizontalAlign;
        double mappedLeft = Math.Clamp((left - leftOffset) / occupiedWidthFraction, 0.0, 1.0);
        double mappedRight = Math.Clamp((right - leftOffset) / occupiedWidthFraction, 0.0, 1.0);
        if (mappedRight <= mappedLeft)
        {
            return new GlanceNormalizedRect(0.0, top, 1.0, bottom);
        }

        return new GlanceNormalizedRect(mappedLeft, top, mappedRight, bottom);
    }

    public static (double EffectiveLuminance, double BrightPixelRatio) SampleEffectiveLuminance(
        GlanceImageAnalysis analysis,
        IReadOnlyList<GlanceWeightedRegion> regions,
        double viewportWidth,
        double viewportHeight,
        GlanceImageFitMode fit,
        GlanceImageFocus focus,
        double imageOpacity,
        bool isHostDarkTheme)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        ArgumentNullException.ThrowIfNull(regions);

        double clampedOpacity = Math.Clamp(imageOpacity, 0.0, 1.0);
        double backdropLuminance = isHostDarkTheme
            ? DarkHostBackdropLuminance
            : LightHostBackdropLuminance;

        if (analysis.GridWidth <= 0 ||
            analysis.GridHeight <= 0 ||
            analysis.LuminanceGrid.Length < analysis.GridWidth * analysis.GridHeight ||
            regions.Count == 0)
        {
            return (backdropLuminance, backdropLuminance >= 0.34 ? 1.0 : 0.0);
        }

        double totalRegionWeight = 0;
        double weightedLuminance = 0;
        double weightedBrightRatio = 0;
        double backdropBright = backdropLuminance >= 0.34 ? 1.0 : 0.0;

        for (int r = 0; r < regions.Count; r++)
        {
            GlanceWeightedRegion region = regions[r];
            if (region.Weight <= 0)
            {
                continue;
            }

            double fitOverlapFraction = ComputeFitOverlapFraction(
                region.Rect,
                viewportWidth,
                viewportHeight,
                analysis.SourceWidth,
                analysis.SourceHeight,
                fit,
                focus);

            double rawLuminance = 0;
            double rawBrightRatio = 0;
            double rawCoverage = 0;
            if (fitOverlapFraction > 0)
            {
                GlanceNormalizedRect uv = MapViewportRegionToImageUv(
                    region.Rect,
                    viewportWidth,
                    viewportHeight,
                    analysis.SourceWidth,
                    analysis.SourceHeight,
                    fit,
                    focus);

                (rawLuminance, rawBrightRatio, rawCoverage) = SampleGridRect(analysis, uv);
            }

            double effectiveCoverage = Math.Clamp(clampedOpacity * rawCoverage * fitOverlapFraction, 0.0, 1.0);
            double effectiveLuminance = (rawLuminance * effectiveCoverage) +
                (backdropLuminance * (1.0 - effectiveCoverage));
            double effectiveBrightRatio = (rawBrightRatio * effectiveCoverage) +
                (backdropBright * (1.0 - effectiveCoverage));

            weightedLuminance += effectiveLuminance * region.Weight;
            weightedBrightRatio += effectiveBrightRatio * region.Weight;
            totalRegionWeight += region.Weight;
        }

        if (totalRegionWeight <= 0)
        {
            return (backdropLuminance, backdropBright);
        }

        return (
            weightedLuminance / totalRegionWeight,
            weightedBrightRatio / totalRegionWeight);
    }

    private static double ComputeFitOverlapFraction(
        GlanceNormalizedRect viewportRect,
        double viewportWidth,
        double viewportHeight,
        int sourceWidth,
        int sourceHeight,
        GlanceImageFitMode fit,
        GlanceImageFocus focus)
    {
        if (fit != GlanceImageFitMode.Fit ||
            viewportWidth <= 0 ||
            viewportHeight <= 0 ||
            sourceWidth <= 0 ||
            sourceHeight <= 0)
        {
            return 1.0;
        }

        double viewportAspect = viewportWidth / viewportHeight;
        double sourceAspect = (double)sourceWidth / sourceHeight;
        if (!double.IsFinite(viewportAspect) ||
            !double.IsFinite(sourceAspect) ||
            Math.Abs(viewportAspect - sourceAspect) < 0.001)
        {
            return 1.0;
        }

        double left = Math.Clamp(viewportRect.Left, 0.0, 1.0);
        double top = Math.Clamp(viewportRect.Top, 0.0, 1.0);
        double right = Math.Clamp(viewportRect.Right, left, 1.0);
        double bottom = Math.Clamp(viewportRect.Bottom, top, 1.0);
        double regionWidth = right - left;
        double regionHeight = bottom - top;
        if (regionWidth <= 0 || regionHeight <= 0)
        {
            return 0.0;
        }

        double occupiedLeft = 0.0;
        double occupiedTop = 0.0;
        double occupiedRight = 1.0;
        double occupiedBottom = 1.0;

        if (sourceAspect > viewportAspect)
        {
            double verticalAlign = focus switch
            {
                GlanceImageFocus.Top => 0.0,
                GlanceImageFocus.Bottom => 1.0,
                _ => 0.5
            };
            double occupiedHeight = viewportAspect / sourceAspect;
            occupiedTop = (1.0 - occupiedHeight) * verticalAlign;
            occupiedBottom = occupiedTop + occupiedHeight;
        }
        else
        {
            double horizontalAlign = focus switch
            {
                GlanceImageFocus.Left => 0.0,
                GlanceImageFocus.Right => 1.0,
                _ => 0.5
            };
            double occupiedWidth = sourceAspect / viewportAspect;
            occupiedLeft = (1.0 - occupiedWidth) * horizontalAlign;
            occupiedRight = occupiedLeft + occupiedWidth;
        }

        double overlapW = Math.Max(0.0, Math.Min(right, occupiedRight) - Math.Max(left, occupiedLeft));
        double overlapH = Math.Max(0.0, Math.Min(bottom, occupiedBottom) - Math.Max(top, occupiedTop));
        return Math.Clamp((overlapW * overlapH) / (regionWidth * regionHeight), 0.0, 1.0);
    }

    public static GlanceTextPolarity ResolvePolarity(
        double effectiveLuminance,
        double brightPixelRatio,
        GlanceTextPolarity? previousPolarity = null)
    {
        if (previousPolarity == GlanceTextPolarity.DarkText)
        {
            return effectiveLuminance >= KeepDarkTextLuminance &&
                brightPixelRatio >= KeepDarkTextBrightRatio
                ? GlanceTextPolarity.DarkText
                : GlanceTextPolarity.LightText;
        }

        return effectiveLuminance >= EnterDarkTextLuminance &&
            brightPixelRatio >= EnterDarkTextBrightRatio
            ? GlanceTextPolarity.DarkText
            : GlanceTextPolarity.LightText;
    }

    public static GlanceResolvedTextAppearance ResolveAppearance(
        GlanceTextColorMode mode,
        bool isHighContrast,
        bool hasVisibleImage,
        bool hasShellCustomBackground,
        bool isHostDarkTheme,
        GlanceImageAnalysis? analysis,
        GlanceStyle effectiveStyle,
        GlancePhotoClockAlignment alignment,
        bool isCompactCalendar,
        double viewportWidth,
        double viewportHeight,
        GlanceImageFitMode imageFit,
        GlanceImageFocus imageFocus,
        double imageOpacity,
        GlanceTextPolarity? previousPolarity = null,
        bool hasExplicitWidgetForeground = false)
    {
        if (isHighContrast ||
            mode == GlanceTextColorMode.FollowWidget ||
            (mode == GlanceTextColorMode.Adaptive && hasExplicitWidgetForeground))
        {
            return new GlanceResolvedTextAppearance(
                UseOverride: false,
                Polarity: isHostDarkTheme ? GlanceTextPolarity.LightText : GlanceTextPolarity.DarkText,
                PrimaryColor: isHostDarkTheme ? LightPrimaryTextColor : DarkPrimaryTextColor,
                SecondaryColor: isHostDarkTheme ? LightSecondaryTextColor : DarkSecondaryTextColor,
                UseLightScrim: !isHostDarkTheme);
        }

        if (mode == GlanceTextColorMode.Light)
        {
            return CreateOverrideAppearance(GlanceTextPolarity.LightText);
        }

        if (mode == GlanceTextColorMode.Dark)
        {
            return CreateOverrideAppearance(GlanceTextPolarity.DarkText);
        }

        // GlanceTextColorMode.Adaptive
        if (!hasVisibleImage || hasShellCustomBackground)
        {
            return new GlanceResolvedTextAppearance(
                UseOverride: false,
                Polarity: isHostDarkTheme ? GlanceTextPolarity.LightText : GlanceTextPolarity.DarkText,
                PrimaryColor: isHostDarkTheme ? LightPrimaryTextColor : DarkPrimaryTextColor,
                SecondaryColor: isHostDarkTheme ? LightSecondaryTextColor : DarkSecondaryTextColor,
                UseLightScrim: !isHostDarkTheme);
        }

        if (analysis is null)
        {
            return CreateOverrideAppearance(previousPolarity ?? GlanceTextPolarity.LightText);
        }

        IReadOnlyList<GlanceWeightedRegion> regions = ResolveTextRegions(
            effectiveStyle,
            alignment,
            isCompactCalendar);
        (double effectiveLuminance, double brightPixelRatio) = SampleEffectiveLuminance(
            analysis,
            regions,
            viewportWidth,
            viewportHeight,
            imageFit,
            imageFocus,
            imageOpacity,
            isHostDarkTheme);

        GlanceTextPolarity polarity = ResolvePolarity(
            effectiveLuminance,
            brightPixelRatio,
            previousPolarity);
        return CreateOverrideAppearance(polarity);
    }

    public static bool? ResolveCompactUseLightForeground(
        GlanceTextColorMode mode,
        bool isHighContrast,
        bool hasVisibleImage,
        bool hasShellCustomBackground,
        bool isHostDarkTheme,
        GlanceImageAnalysis? analysis,
        double imageOpacity,
        double viewportWidth = 260,
        double viewportHeight = 48,
        bool hasExplicitWidgetForeground = false)
    {
        GlanceResolvedTextAppearance resolved = ResolveAppearance(
            mode,
            isHighContrast,
            hasVisibleImage,
            hasShellCustomBackground,
            isHostDarkTheme,
            analysis,
            GlanceStyle.MonthCalendar,
            GlancePhotoClockAlignment.Center,
            isCompactCalendar: true,
            viewportWidth: viewportWidth,
            viewportHeight: viewportHeight,
            imageFit: GlanceImageFitMode.Fill,
            imageFocus: GlanceImageFocus.Center,
            imageOpacity: imageOpacity,
            previousPolarity: null,
            hasExplicitWidgetForeground: hasExplicitWidgetForeground);
        if (!resolved.UseOverride)
        {
            return null;
        }

        return resolved.Polarity == GlanceTextPolarity.LightText;
    }

    private static GlanceResolvedTextAppearance CreateOverrideAppearance(GlanceTextPolarity polarity) =>
        polarity == GlanceTextPolarity.DarkText
            ? new GlanceResolvedTextAppearance(
                UseOverride: true,
                Polarity: GlanceTextPolarity.DarkText,
                PrimaryColor: DarkPrimaryTextColor,
                SecondaryColor: DarkSecondaryTextColor,
                UseLightScrim: true)
            : new GlanceResolvedTextAppearance(
                UseOverride: true,
                Polarity: GlanceTextPolarity.LightText,
                PrimaryColor: LightPrimaryTextColor,
                SecondaryColor: LightSecondaryTextColor,
                UseLightScrim: false);

    private static (double Luminance, double BrightRatio, double Coverage) SampleGridRect(
        GlanceImageAnalysis analysis,
        GlanceNormalizedRect uv)
    {
        int gridWidth = analysis.GridWidth;
        int gridHeight = analysis.GridHeight;
        double startX = Math.Clamp(uv.Left, 0.0, 1.0) * gridWidth;
        double endX = Math.Clamp(uv.Right, uv.Left, 1.0) * gridWidth;
        double startY = Math.Clamp(uv.Top, 0.0, 1.0) * gridHeight;
        double endY = Math.Clamp(uv.Bottom, uv.Top, 1.0) * gridHeight;

        int minGx = Math.Clamp((int)Math.Floor(startX), 0, gridWidth - 1);
        int maxGx = Math.Clamp((int)Math.Ceiling(endX) - 1, minGx, gridWidth - 1);
        int minGy = Math.Clamp((int)Math.Floor(startY), 0, gridHeight - 1);
        int maxGy = Math.Clamp((int)Math.Ceiling(endY) - 1, minGy, gridHeight - 1);

        double lumWeightedSum = 0;
        double brightWeightedSum = 0;
        double opaqueAreaSum = 0;
        double coverageWeightedSum = 0;
        double areaSum = 0;
        int cellCount = gridWidth * gridHeight;
        bool hasBrightGrid = analysis.BrightRatioGrid.Length >= cellCount;
        bool hasCoverageGrid = analysis.CoverageGrid is { Length: >= 1 } cov && cov.Length >= cellCount;

        for (int gy = minGy; gy <= maxGy; gy++)
        {
            double cellTop = gy;
            double cellBottom = gy + 1;
            double overlapY = Math.Max(0.0, Math.Min(endY, cellBottom) - Math.Max(startY, cellTop));
            if (overlapY <= 0)
            {
                overlapY = 1e-3;
            }

            int rowOffset = gy * gridWidth;
            for (int gx = minGx; gx <= maxGx; gx++)
            {
                double cellLeft = gx;
                double cellRight = gx + 1;
                double overlapX = Math.Max(0.0, Math.Min(endX, cellRight) - Math.Max(startX, cellLeft));
                if (overlapX <= 0)
                {
                    overlapX = 1e-3;
                }

                double area = overlapX * overlapY;
                int index = rowOffset + gx;
                double cellLum = analysis.LuminanceGrid[index] / 255.0;
                double cellBright = hasBrightGrid
                    ? analysis.BrightRatioGrid[index] / 255.0
                    : (cellLum >= 0.34 ? 1.0 : 0.0);
                double cellCov = hasCoverageGrid
                    ? analysis.CoverageGrid![index] / 255.0
                    : 1.0;

                double sampleWeight = area * cellCov;
                lumWeightedSum += cellLum * sampleWeight;
                brightWeightedSum += cellBright * sampleWeight;
                opaqueAreaSum += sampleWeight;
                coverageWeightedSum += cellCov * area;
                areaSum += area;
            }
        }

        if (areaSum <= 0)
        {
            return (0, 0, 0);
        }

        double coverage = Math.Clamp(coverageWeightedSum / areaSum, 0.0, 1.0);
        if (opaqueAreaSum <= 0)
        {
            return (0, 0, 0);
        }

        return (
            lumWeightedSum / opaqueAreaSum,
            brightWeightedSum / opaqueAreaSum,
            coverage);
    }
}
