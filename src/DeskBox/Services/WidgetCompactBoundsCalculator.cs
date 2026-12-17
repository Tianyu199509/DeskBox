using DeskBox.Models;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace DeskBox.Services;

public enum WidgetCompactWidthTier
{
    Narrow,
    Standard,
    Wide
}

public static class WidgetCompactBoundsCalculator
{
    public const double MinWidth = 144;
    public const double MaxWidth = 480;
    public const double MaxAlignedWidth = 1200;
    public const double MinimalWidth = 172;
    public const double SummaryWidth = 248;
    public const double SmartWidth = 272;
    public const double SmartMediaWidth = 320;
    public const double Height = 42;
    public const double SmartDetailHeight = 52;
    public const double StandardWidthThreshold = 210;
    public const double WideWidthThreshold = 300;
    public const double CornerAttachmentToleranceDips = 3;

    /// <summary>
    /// Checks whether a free-arrangement capsule shares at least one corner
    /// pivot with its expanded panel within DPI rounding tolerance (#1444).
    /// When <c>false</c> on the same monitor (e.g. legacy backup data, edge
    /// clamping divergence, or prior mode transitions), collapsing or
    /// re-expanding from the stale capsule would teleport the widget away from
    /// its authoritative expanded placement.
    /// </summary>
    public static bool IsCompactPlacementAttachedToExpanded(
        RectInt32 compactBounds,
        RectInt32 expandedBounds,
        double dpiScale = 1.0)
    {
        double scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1.0;
        int tolerance = Math.Max(3, (int)Math.Ceiling(CornerAttachmentToleranceDips * scale));

        long compactRight = (long)compactBounds.X + Math.Max(1, compactBounds.Width);
        long compactBottom = (long)compactBounds.Y + Math.Max(1, compactBounds.Height);
        long expandedRight = (long)expandedBounds.X + Math.Max(1, expandedBounds.Width);
        long expandedBottom = (long)expandedBounds.Y + Math.Max(1, expandedBounds.Height);

        bool sharesHorizontalCornerEdge =
            Math.Abs((long)compactBounds.X - expandedBounds.X) <= tolerance ||
            Math.Abs(compactRight - expandedRight) <= tolerance;
        bool sharesVerticalCornerEdge =
            Math.Abs((long)compactBounds.Y - expandedBounds.Y) <= tolerance ||
            Math.Abs(compactBottom - expandedBottom) <= tolerance;
        return sharesHorizontalCornerEdge && sharesVerticalCornerEdge;
    }

    public static RectInt32 Calculate(
        RectInt32 expandedBounds,
        string? positionAnchor,
        double dpiScale,
        string? contentMode,
        WidgetKind widgetKind = WidgetKind.File,
        double? compactWidth = null,
        bool clampCustomWidth = true,
        string? heightContentMode = null,
        double compactHeight = 0)
    {
        double scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1;
        double logicalWidth = ResolveLogicalWidth(
            contentMode,
            widgetKind,
            compactWidth,
            clampCustomWidth);
        int width = Math.Max(1, (int)Math.Round(logicalWidth * scale));
        int height = Math.Max(
            1,
            (int)Math.Round(ResolveLogicalHeight(heightContentMode ?? contentMode, widgetKind, compactHeight) * scale));
        bool anchorRight = positionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom;
        bool anchorBottom = positionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom;
        int x = anchorRight ? expandedBounds.X + expandedBounds.Width - width : expandedBounds.X;
        int y = anchorBottom ? expandedBounds.Y + expandedBounds.Height - height : expandedBounds.Y;
        return new RectInt32(x, y, width, height);
    }

    public static RectInt32 Resolve(
        WidgetConfig config,
        RectInt32 expandedBounds,
        double dpiScale,
        string? contentMode,
        bool alignToExpandedWidth = false,
        string? heightContentMode = null,
        string? expansionDirection = null,
        RectInt32? resolvedWorkArea = null,
        double compactHeight = 0)
    {
        double? compactWidth = alignToExpandedWidth
            ? config.Width
            : config.CompactWidth;
        if (config.CompactPlacement is not { } placement)
        {
            string effectiveAnchor = expansionDirection is null
                ? (config.PositionAnchor ?? WidgetPositionAnchors.LeftTop)
                : WidgetCompactExpansionDirectionPolicy.ResolveDerivedPositionAnchor(
                    config.PositionAnchor,
                    expansionDirection);
            return Calculate(
                expandedBounds,
                effectiveAnchor,
                dpiScale,
                contentMode,
                config.WidgetKind,
                compactWidth,
                clampCustomWidth: !alignToExpandedWidth,
                heightContentMode: heightContentMode,
                compactHeight: compactHeight);
        }

        var placementConfig = new WidgetConfig
        {
            X = placement.X,
            Y = placement.Y,
            Width = ResolveLogicalWidth(
                contentMode,
                config.WidgetKind,
                compactWidth,
                clampCustomWidth: !alignToExpandedWidth),
            Height = ResolveLogicalHeight(heightContentMode ?? contentMode, config.WidgetKind, compactHeight),
            BoundsCoordinateVersion = placement.BoundsCoordinateVersion,
            PositionAnchor = placement.PositionAnchor,
            PositionMarginX = placement.PositionMarginX,
            PositionMarginY = placement.PositionMarginY,
            // The capsule is derived from its surface (spec 4.4): monitor
            // identity comes from the surface so a stale capsule reference
            // can never pull the capsule onto the old screen; the capsule
            // itself only contributes the anchor and margins. Binding fields
            // share the surface's intent as before.
            PositionMonitorKey = config.PositionMonitorKey,
            PositionMonitorDeviceName = config.PositionMonitorDeviceName,
            PositionMonitorStableId = config.PositionMonitorStableId,
            PositionMonitorWasPrimary = config.PositionMonitorWasPrimary,
            ScreenBindingMode = config.ScreenBindingMode,
            BoundScreenId = config.BoundScreenId
        };
        RectInt32 resolved = resolvedWorkArea is { } area
            ? WidgetPositioningService.ResolveOnWorkArea(placementConfig, area, dpiScale, out _)
            : WidgetPositioningService.ResolveBoundsForCurrentTopology(placementConfig);
        double resolvedScale = resolvedWorkArea.HasValue ? dpiScale : WidgetPositioningService.GetDpiScale(
            DisplayArea.GetFromRect(resolved, DisplayAreaFallback.Nearest).WorkArea);
        return ApplyCompactSizeToResolvedPlacement(
            resolved,
            placement.PositionAnchor,
            resolvedScale,
            placementConfig.Width,
            placementConfig.Height,
            clampLogicalWidth: !alignToExpandedWidth);
    }

    public static RectInt32 ApplyCompactSizeToResolvedPlacement(
        RectInt32 resolvedBounds,
        string? positionAnchor,
        double dpiScale,
        double logicalWidth,
        double logicalHeight = Height,
        bool clampLogicalWidth = true)
    {
        double scale = double.IsFinite(dpiScale) && dpiScale > 0 ? dpiScale : 1;
        double normalizedWidth = clampLogicalWidth
            ? ClampLogicalWidth(logicalWidth)
            : ClampAlignedLogicalWidth(logicalWidth);
        int width = Math.Max(1, (int)Math.Round(normalizedWidth * scale));
        int height = Math.Max(1, (int)Math.Round(Math.Max(1, logicalHeight) * scale));
        bool anchorRight = positionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom;
        bool anchorBottom = positionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom;
        int x = anchorRight ? resolvedBounds.X + resolvedBounds.Width - width : resolvedBounds.X;
        int y = anchorBottom ? resolvedBounds.Y + resolvedBounds.Height - height : resolvedBounds.Y;
        return new RectInt32(x, y, width, height);
    }

    public static RectInt32 ApplySizeToStablePlacement(
        RectInt32 stableBounds,
        int width,
        int height,
        string? positionAnchor)
    {
        int safeWidth = Math.Max(1, width);
        int safeHeight = Math.Max(1, height);
        bool anchorRight = positionAnchor is WidgetPositionAnchors.RightTop or WidgetPositionAnchors.RightBottom;
        bool anchorBottom = positionAnchor is WidgetPositionAnchors.LeftBottom or WidgetPositionAnchors.RightBottom;
        return new RectInt32(
            anchorRight ? stableBounds.X + stableBounds.Width - safeWidth : stableBounds.X,
            anchorBottom ? stableBounds.Y + stableBounds.Height - safeHeight : stableBounds.Y,
            safeWidth,
            safeHeight);
    }

    public static RectInt32 AnchorExpandedBoundsToCompact(
        RectInt32 compactBounds,
        RectInt32 expandedBounds,
        string? positionAnchor,
        RectInt32 workArea)
    {
        WidgetCompactExpansionAnchor anchor =
            WidgetCompactExpansionCalculator.FromPositionAnchor(positionAnchor) ??
            WidgetCompactExpansionAnchor.LeftTop;
        return WidgetCompactExpansionCalculator.Resolve(
            compactBounds,
            new SizeInt32(expandedBounds.Width, expandedBounds.Height),
            workArea,
            [anchor]).ExpandedBounds;
    }

    public static SizeInt32 ResolveExpandedSizeForWidthMode(
        RectInt32 compactBounds,
        SizeInt32 expandedSize,
        string? widthMode)
    {
        int width = SettingsService.NormalizeWidgetCompactWidthMode(widthMode) ==
            SettingsService.WidgetCompactWidthModeAligned
                ? Math.Max(1, compactBounds.Width)
                : Math.Max(1, expandedSize.Width);
        return new SizeInt32(width, Math.Max(1, expandedSize.Height));
    }

    public static double ResolveLogicalWidth(
        string? contentMode,
        WidgetKind widgetKind,
        double? compactWidth = null,
        bool clampCustomWidth = true)
    {
        if (compactWidth is { } customWidth && double.IsFinite(customWidth))
        {
            return clampCustomWidth
                ? ClampLogicalWidth(customWidth)
                : ClampAlignedLogicalWidth(customWidth);
        }

        if (string.Equals(
                contentMode,
                SettingsService.WidgetCompactContentModeMinimal,
                StringComparison.Ordinal))
        {
            return MinimalWidth;
        }

        if (string.Equals(
                contentMode,
                SettingsService.WidgetCompactContentModeSmart,
                StringComparison.Ordinal))
        {
            return widgetKind == WidgetKind.Music ? SmartMediaWidth : SmartWidth;
        }

        return SummaryWidth;
    }

    // Reserve the tallest permitted single title for every member of a bar.
    // Text scale is independent of display DPI. Never write this floor back to settings.
    internal static double EffectiveHeight(WidgetShellSettingsSlice shell) =>
        AccessibleHeight(shell.WidgetCompactContentMode, shell.WidgetCompactHeight,
            WindowsCompatibilityService.ResolveSystemTextScaleFactor());

    internal static double AccessibleHeight(string? mode, double requested, double textScale)
    {
        double scale = WindowsCompatibilityService.NormalizeSystemTextScaleFactor(textScale);
        double minimum = Math.Ceiling(Contracts.WidgetLayoutOptions.MaximumFontSize * 1.4 * scale) + 8;
        return Math.Max(minimum, ResolveLogicalHeight(mode, WidgetKind.File, requested));
    }

    public static double ResolveLogicalHeight(string? contentMode, WidgetKind widgetKind, double compactHeight = 0)
    {
        double requested = Contracts.WidgetLayoutOptions.Height(compactHeight);
        if (requested > 0) return requested;

        // The Smart presentation is the shared high-density capsule treatment.
        // Keep every widget kind on the same outer height so mixed capsule bars
        // do not alternate between short and tall items.
        bool usesSmartDetailLayout = string.Equals(
            contentMode,
            SettingsService.WidgetCompactContentModeSmart,
            StringComparison.Ordinal);
        return usesSmartDetailLayout ? SmartDetailHeight : Height;
    }

    /// <summary>
    /// An expanded panel must stay taller than its own capsule by this margin
    /// (DIP). At or below the capsule height the "expanded" window is only a
    /// capsule-sized strip: no content fits and the expansion turns into a pure
    /// position move.
    /// </summary>
    public const double MinExpandedHeightAboveCapsuleDips = 8;

    public static double ResolveMinimumExpandedLogicalHeight(double capsuleLogicalHeight)
    {
        return Math.Max(1, capsuleLogicalHeight) + MinExpandedHeightAboveCapsuleDips;
    }

    internal static int MinimumExpandedPhysicalHeight(double capsuleHeight, double scale) =>
        (int)Math.Ceiling(ResolveMinimumExpandedLogicalHeight(capsuleHeight) * scale);

    /// <summary>
    /// True when a persisted expanded height does not clear the capsule height,
    /// i.e. capsule bounds were captured as the expanded size, or the panel was
    /// resized below its capsule before the floor existed.
    /// </summary>
    public static bool IsExpandedHeightDegenerate(
        double expandedLogicalHeight,
        double capsuleLogicalHeight)
    {
        return double.IsFinite(expandedLogicalHeight) &&
            expandedLogicalHeight < ResolveMinimumExpandedLogicalHeight(capsuleLogicalHeight);
    }

    public static double ClampLogicalWidth(double width)
    {
        double finiteWidth = double.IsFinite(width) ? width : SummaryWidth;
        return Math.Clamp(finiteWidth, MinWidth, MaxWidth);
    }

    public static double ClampAlignedLogicalWidth(double width)
    {
        double finiteWidth = double.IsFinite(width) ? width : SummaryWidth;
        return Math.Clamp(finiteWidth, MinWidth, MaxAlignedWidth);
    }

    public static WidgetCompactWidthTier ResolveWidthTier(double logicalWidth)
    {
        double width = double.IsFinite(logicalWidth) ? logicalWidth : SummaryWidth;
        if (width < StandardWidthThreshold)
        {
            return WidgetCompactWidthTier.Narrow;
        }

        return width < WideWidthThreshold
            ? WidgetCompactWidthTier.Standard
            : WidgetCompactWidthTier.Wide;
    }

    public static double ResolveOuterCornerRadius(string? cornerPreference)
    {
        return cornerPreference switch
        {
            SettingsService.WidgetCornerPreferenceSquare => 0,
            SettingsService.WidgetCornerPreferenceSmall => 4,
            SettingsService.WidgetCornerPreferenceRound => 8,
            SettingsService.WidgetCornerPreferenceLarge => 16,
            _ => 16
        };
    }

    public static double ResolveInnerCornerRadius(string? cornerPreference)
    {
        return cornerPreference switch
        {
            SettingsService.WidgetCornerPreferenceSquare => 0,
            SettingsService.WidgetCornerPreferenceSmall => 2,
            SettingsService.WidgetCornerPreferenceRound => 4,
            SettingsService.WidgetCornerPreferenceLarge => 8,
            _ => 8
        };
    }

    public static double ResolveMediaCornerRadius(
        string? mode,
        string? cornerPreference)
    {
        return SettingsService.NormalizeWidgetCompactMediaCornerMode(mode) switch
        {
            SettingsService.WidgetCompactMediaCornerSquare => 0,
            SettingsService.WidgetCompactMediaCornerSmall => 4,
            SettingsService.WidgetCompactMediaCornerRound => Height / 2,
            _ => ResolveInnerCornerRadius(cornerPreference)
        };
    }

    public static void CapturePlacement(
        WidgetConfig config,
        RectInt32 bounds,
        string? expansionDirection = null)
    {
        // Kept for source compatibility with older callers. Compact position
        // capture is intentionally independent of expansion direction.
        _ = expansionDirection;
        RectInt32 workArea = DisplayArea.GetFromRect(bounds, DisplayAreaFallback.Nearest).WorkArea;
        CapturePlacementCore(config, bounds, workArea);
    }

    /// <summary>
    /// The capture math isolated from the WinAppSDK <see cref="DisplayArea"/>
    /// probe: the CI unit-test host has no Windows App SDK WinRT classes
    /// registered (activation throws REGDB_E_CLASSNOTREG), so tests exercise
    /// this core with a synthetic work area while production resolves the
    /// real one at the <see cref="CapturePlacement"/> entry point.
    /// </summary>
    internal static void CapturePlacementCore(
        WidgetConfig config,
        RectInt32 bounds,
        RectInt32 workArea,
        WidgetScreenInfo? display = null)
    {
        var placementConfig = new WidgetConfig { BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion };
        if (display is not null)
        {
            WidgetPositioningService.CaptureOnDisplay(placementConfig, bounds, display);
        }
        else
        {
            WidgetPositioningService.CaptureAnchor(placementConfig, bounds, workArea);
            WidgetPositioningService.UpdateConfigFromPhysicalBounds(placementConfig, bounds, workArea);
        }

        config.CompactPlacement = new WidgetCompactPlacement
        {
            X = placementConfig.X,
            Y = placementConfig.Y,
            PositionAnchor = placementConfig.PositionAnchor,
            PositionMarginX = placementConfig.PositionMarginX,
            PositionMarginY = placementConfig.PositionMarginY,
            // Derived fields (spec 4.4): the stored capsule monitor identity
            // always mirrors the surface's identity, never its own snapshot.
            PositionMonitorKey = config.PositionMonitorKey,
            PositionMonitorDeviceName = config.PositionMonitorDeviceName,
            PositionMonitorStableId = config.PositionMonitorStableId,
            PositionMonitorWasPrimary = config.PositionMonitorWasPrimary,
            BoundsCoordinateVersion = WidgetConfig.CurrentBoundsCoordinateVersion
        };
    }
}
